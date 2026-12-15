using System.Xml.Linq;
using DeviceControl.Desktop.Policies;
using DeviceControl.Formats.Windows;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed record ReviewedMediaProposal(ProjectPolicy Copy, string Preview)
{
    internal static void RequireUncontestedReview(Project project, ProjectDenyDraft selected)
    {
        if (!OfflinePolicies.HasReviewBinding(selected) ||
            selected.Provenance is not { MediaEvidence: { } selectedMedia } proof)
            return;

        foreach (var other in project.DenyDrafts)
        {
            if (other == selected || other.PolicyId != selected.PolicyId || !Same(other.RuleId, selected.RuleId) ||
                !Same(other.Operation, selected.Operation) || !OfflinePolicies.HasReviewBinding(other) ||
                other.Provenance is not { MediaEvidence: { } otherMedia } otherProof ||
                otherProof.PolicySha256 != proof.PolicySha256)
                continue;

            // A single returned result can corroborate a tuple that contradicts a different result for the same event.
            var sameEvent = proof.EventSha256 is not null && proof.EventSha256 == otherProof.EventSha256;
            var samePath = Same(selectedMedia.InstancePath, otherMedia.InstancePath);
            var sameSerialAndModel = Same(selectedMedia.SerialNumber, otherMedia.SerialNumber) &&
                Same(selectedMedia.VendorId, otherMedia.VendorId) && Same(selectedMedia.ProductId, otherMedia.ProductId);
            if (sameEvent && !(samePath && sameSerialAndModel) &&
                CompleteIdentity(selectedMedia) && CompleteIdentity(otherMedia))
                throw ConflictingReview();

            if (otherMedia.ConflictingObservations <= 0 &&
                otherMedia.Status != nameof(UsbStorReviewStatus.SerialDisagreement))
                continue;

            // Also consider conflicts found within a result. The older digest and
            // corroborated descriptors cover saved reviews without stable event keys.
            if (sameEvent || proof.EvidenceSha256 == otherProof.EvidenceSha256 || samePath ||
                otherMedia.ConflictingObservations > 0 && sameSerialAndModel)
                throw ConflictingReview();
        }

        static InvalidOperationException ConflictingReview() =>
            new("A saved review records conflicting device identity for this event or device " +
                "on the current rule and operation. Investigate the conflicting evidence before proposing an exception.");

        static bool CompleteIdentity(DraftMediaEvidence media) =>
            UsbStorReview.CheckIdentity(new(media.InstancePath, media.SerialNumber, media.VendorId, media.ProductId)) ==
                UsbStorReviewStatus.Corroborated;

        static bool Same(string? left, string? right) =>
            !string.IsNullOrEmpty(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    internal static ReviewedMediaProposal Create(ProjectPolicy baseline, ProjectDenyDraft draft)
    {
        if (draft.PolicyId != baseline.Id || draft.Provenance?.PolicySha256 != OfflinePolicies.PolicyDigest(baseline))
            throw new InvalidOperationException("Review the deny event again in Hunting against the current policy revision.");
        if (baseline.Platform != Platform.Windows || baseline.Format != "WindowsXmlPair" || baseline.Secondary is null)
            throw new InvalidOperationException("Choose a Windows XML policy and review its deny event in Hunting.");

        if (!OfflinePolicies.HasReviewBinding(draft) || draft.Provenance?.MediaEvidence is not { } evidence)
            throw new InvalidOperationException("The saved review has missing or inconsistent evidence binding. Review the deny event again in Hunting.");

        var path = draft.Identifier;
        var identity = new MediaFields(evidence.InstancePath, evidence.SerialNumber, evidence.VendorId, evidence.ProductId);
        var status = UsbStorReview.CheckIdentity(identity);
        if (evidence.ConflictingObservations > 0)
            throw new InvalidOperationException($"The result contains {evidence.ConflictingObservations} conflicting observations for this path or serial. " +
                "Investigate conflicting endpoint, serial, or model data, then review an unambiguous deny event.");
        if (status == UsbStorReviewStatus.SerialDisagreement)
            throw new InvalidOperationException("MediaSerialNumber disagrees with the instance path. Collect and review corroborating evidence from the same deny event.");
        if (status == UsbStorReviewStatus.UnsupportedPath)
            throw new InvalidOperationException("Review a deny event with a supported serial-backed USBSTOR Disk path. " +
                "Topology-generated IDs, malformed paths, and wildcard paths are unsupported.");
        if (status != UsbStorReviewStatus.Corroborated || evidence.Status != nameof(UsbStorReviewStatus.Corroborated) ||
            draft.IdentifierKind != nameof(IdentifierKind.InstancePath) || draft.Product is not null ||
            !string.Equals(path, identity.InstancePath, StringComparison.Ordinal) ||
            evidence.RepeatedObservations < 0 || evidence.SameModelObservations < 0 || evidence.IncompleteObservations < 0 ||
            evidence.ConflictingObservations != 0)
            throw new InvalidOperationException("Review a deny event with a literal USBSTOR path, corroborating MediaSerialNumber, " +
                "four-digit hexadecimal MediaVendorId and MediaProductId, and endpoint DeviceId from the same row.");

        var vendorProduct = WindowsInventoryMatch.FromIdentifiers(identity.VendorId!, identity.ProductId!, identity.SerialNumber)!;

        // Hunting records the operation family. Each supported mask covers exactly that family
        // at the disk and file-system layers, with no bits for any other operation.
        var (mask, layers) = draft.Operation switch
        {
            nameof(DeniedOperation.Read) => (9u, "disk 1 + file system 8"),
            nameof(DeniedOperation.Write) => (18u, "disk 2 + file system 16"),
            nameof(DeniedOperation.Execute) => (36u, "disk 4 + file system 32"),
            _ => throw new InvalidOperationException("Review a Windows Read, Write, or Execute deny event in Hunting.")
        };

        WindowsPolicy source;
        try { source = WindowsPolicy.Import(baseline.Primary, baseline.Secondary); }
        catch (FormatException)
        {
            throw new InvalidOperationException("Review a Windows XML pair with supported, unqualified group and rule roots.");
        }
        var (sourceGroups, sourceRules) = source.Snapshot();
        if (!SupportedDocument(sourceGroups, "Group") || !SupportedDocument(sourceRules, "PolicyRule"))
            throw new InvalidOperationException("Review a Windows XML pair without unsupported namespaces, root children, or root attributes.");
        var diagnostics = source.Validate();
        if (diagnostics.Count > 0)
            throw new InvalidOperationException("Resolve Windows policy validation errors before proposing an exception.");

        var normalizeGroupsRoot = sourceGroups.Root!.Name == "Groups";
        var groupId = Guid.NewGuid().ToString("B");
        var candidate = source.Edit((groups, rules) =>
        {
            var matches = rules.Root!.Elements("PolicyRule").Where(item => item.Elements("Name").Any(name =>
                string.Equals(name.Value.Trim(), draft.ObservedPolicyName, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (matches.Length != 1 || !Guid.TryParse(draft.RuleId, out var ruleId) ||
                Guid.Parse(matches[0].Attribute("Id")!.Value) != ruleId)
                throw new InvalidOperationException("The observed rule name and ID must identify one rule. Resolve duplicate names or review the correct rule in Hunting.");

            var rule = matches[0];
            var include = rule.Element("IncludedIdList");
            var exclude = rule.Element("ExcludedIdList");
            var entry = rule.Element("Entry");
            if (!Plain(rule, "Id") || !Children(rule, "Name", "IncludedIdList", "ExcludedIdList", "Entry") ||
                !Scalar(rule, "Name") || include is null || !Plain(include) || !Children(include, "GroupId") ||
                !Scalar(include, "GroupId") || (exclude is not null && (!Plain(exclude) || !Children(exclude))) ||
                entry is null || !Plain(entry, "Id") || !Children(entry, "Type", "Options", "AccessMask") ||
                !Scalar(entry, "Type") || !Scalar(entry, "Options") || !Scalar(entry, "AccessMask") ||
                WindowsPolicy.ReadEntryType(entry) != "Deny" || entry.Element("Options")!.Value.Trim() != "0")
                throw new InvalidOperationException("Choose a simple rule with one included removable-media group, no exclusions, " +
                    "and exactly one unconditional Deny entry with Options 0.");

            if (WindowsPolicy.ReadAccessMask(entry) != mask)
                throw new InvalidOperationException($"Choose a rule that denies only {draft.Operation} with AccessMask {mask} ({layers}). " +
                    "An exclusion applies to every entry and access bit on its rule.");

            var includedId = Guid.Parse(include.Element("GroupId")!.Value);
            var group = groups.Root!.Elements("Group").Single(item => Guid.Parse(item.Attribute("Id")!.Value) == includedId);
            var descriptors = group.Element("DescriptorIdList");
            if (!Plain(group, "Id", "Type", "MatchType") || !Children(group, "Name", "MatchType", "DescriptorIdList") ||
                (group.Element("Name") is { } label && (!Scalar(group, "Name") || string.IsNullOrWhiteSpace(label.Value))) ||
                (string?)group.Attribute("Type") is not (null or "Device") ||
                (group.Element("MatchType")?.Value ?? (string?)group.Attribute("MatchType")) is not ("MatchAll" or "MatchAny") ||
                (group.Element("MatchType") is not null && !Scalar(group, "MatchType")) ||
                descriptors is null || !Plain(descriptors) || !Children(descriptors, "PrimaryId") ||
                !Scalar(descriptors, "PrimaryId") || descriptors.Element("PrimaryId")!.Value != WindowsInventoryMatch.PrimaryId)
                throw new InvalidOperationException("Choose a rule whose included group matches only PrimaryId RemovableMediaDevices. " +
                    "The reviewed instance must be provably in scope before it can be excluded.");

            if (normalizeGroupsRoot)
                groups.Root!.Name = "PolicyGroups";
            groups.Root!.Add(new XElement("Group", new XAttribute("Id", groupId), new XAttribute("Type", "Device"),
                new XElement("Name", "Reviewed removable-media instance"),
                new XElement("MatchType", "MatchAll"),
                new XElement("DescriptorIdList",
                    new XElement("PrimaryId", WindowsInventoryMatch.PrimaryId),
                    new XElement("InstancePathId", path),
                    new XElement("VID_PID", vendorProduct.VendorProduct),
                    new XElement("SerialNumberId", vendorProduct.SerialNumber))));
            if (exclude is null)
            {
                exclude = new XElement("ExcludedIdList");
                include.AddAfterSelf(exclude);
            }
            exclude.Add(new XElement("GroupId", groupId));
        });
        var (primary, secondary) = candidate.Export();
        var copy = baseline with
        {
            Id = Guid.NewGuid(), Name = $"{baseline.Name.Trim()} (reviewed exception)", Primary = primary, Secondary = secondary
        };
        return new(copy,
            $"Source policy · {baseline.Name} ({baseline.Id})\n" +
            $"Affected rule · {draft.ObservedPolicyName} ({draft.RuleId})\n" +
            $"Reviewed operation · {draft.Operation}, AccessMask {mask} ({layers})\n\n" +
            (normalizeGroupsRoot ? "The working copy uses the Defender GPO PolicyGroups root in place of Groups. Existing group elements are preserved.\n\n" : "") +
            "Add one Device group using MatchAll and reference it in this rule’s ExcludedIdList. All four criteria must match.\n" +
            $"PrimaryId · {WindowsInventoryMatch.PrimaryId}\nInstancePathId · {path}\n" +
            $"VID_PID · {vendorProduct.VendorProduct}\nSerialNumberId · {vendorProduct.SerialNumber}\n\n" +
            $"In the reviewed result, {evidence.RepeatedObservations} repeat observations on the same endpoint, " +
            $"{evidence.SameModelObservations} distinct-identity same-model observations, " +
            $"{evidence.ConflictingObservations} conflicting observations, and {evidence.IncompleteObservations} incomplete observations. " +
            "Cloned or reused hardware IDs can still match.\n\n" +
            "This changes one rule in a separate local working copy. Other rules or default enforcement may still deny the operation.");
    }

    private static bool SupportedDocument(XDocument document, XName childName) =>
        document.Root is { HasAttributes: false } root && root.Elements().All(child => child.Name == childName) &&
        document.Nodes().Concat(root.Nodes()).All(node =>
            node is XElement or XComment || node is XText text && string.IsNullOrWhiteSpace(text.Value)) &&
        root.Descendants().All(element => element.Name.Namespace == XNamespace.None &&
            element.Attributes().All(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.Namespace == XNamespace.None));

    private static bool Plain(XElement element, params string[] attributes) =>
        element.Attributes().All(attribute => attributes.Any(name => attribute.Name == name));

    private static bool Children(XElement element, params string[] names) =>
        element.Elements().All(child => names.Any(name => child.Name == name)) &&
        element.Elements().GroupBy(child => child.Name).All(items => items.Count() == 1) &&
        element.Nodes().All(node => node is XElement or XComment || node is XText text && string.IsNullOrWhiteSpace(text.Value));

    private static bool Scalar(XElement element, string name) =>
        element.Element(name) is { HasElements: false, HasAttributes: false } value &&
        value.Nodes().All(node => node is XText);
}
