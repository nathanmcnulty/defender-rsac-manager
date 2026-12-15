using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;
using DeviceControl.Desktop;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Hunting;
using DeviceControl.Projects;

internal sealed partial class FixtureApp
{
    private static async Task ExerciseReviewedMediaProposal(IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window, ScriptedPicker pickers, string root, string projectPath)
    {
        var session = window.Session;
        var project = session.RequireProject();
        var draft = project.DenyDrafts.Single();
        var original = project.Policies.Single(policy => policy.Id == draft.PolicyId);

        var evidence = draft.Provenance!.MediaEvidence!;
        Require(OfflinePolicies.HasReviewBinding(draft) && evidence is
            { SameModelObservations: 1, RepeatedObservations: 0, ConflictingObservations: 0, IncompleteObservations: 1 },
            "The saved draft did not persist corroborated identity and coverage.");
        Reject(original, draft with { Operation = "Read" }, "AccessMask 9");
        foreach (var (operation, mask) in new[] { ("Read", 9), ("Execute", 36) })
        {
            var policy = WithRules(original.Secondary!.Replace(">18<", $">{mask}<"));
            var proposal = ReviewedMediaProposal.Create(policy, Bind(policy, draft with { Operation = operation }));
            Require(proposal.Preview.Contains($"{operation}, AccessMask {mask}") &&
                proposal.Copy.Secondary!.Contains($"<AccessMask>{mask}</AccessMask>"),
                $"The {operation} exception did not preserve its exact mask.");
        }
        Reject(WithRules(original.Secondary!.Replace(">18<", ">27<")), draft, "AccessMask 18");
        Reject(WithRules(original.Secondary.Replace("</Entry>", """
            </Entry><Entry Id="{bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb}">
            <Type>AuditDenied</Type><Options>0</Options><AccessMask>18</AccessMask></Entry>
            """)), draft, "exactly one");
        Reject(WithRules(original.Secondary.Replace("</Entry>", "<SID>S-1-1-0</SID></Entry>")), draft, "unconditional");
        Reject(WithRules(original.Secondary.Replace("<Entry ", "<ExcludedIdList><GroupId>" + FirstWindowsId +
            "</GroupId></ExcludedIdList><Entry ")), draft, "no exclusions");
        Reject(original with { Primary = original.Primary.Replace("RemovableMediaDevices", "WpdDevices") },
            draft, "provably in scope");
        var duplicate = new XElement(XDocument.Parse(original.Secondary).Root!.Element("PolicyRule")!);
        duplicate.SetAttributeValue("Id", "{bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb}");
        duplicate.Element("Entry")!.SetAttributeValue("Id", "{cccccccc-cccc-4ccc-8ccc-cccccccccccc}");
        Reject(WithRules(original.Secondary.Replace("</PolicyRules>", duplicate + "</PolicyRules>")), draft, "identify one rule");
        Reject(original with { Primary = original.Primary.Replace("<Groups>", "<Groups Mode=\"unsupported\">") },
            draft, "root attributes");
        Reject(WithRules(original.Secondary.Replace("</PolicyRules>", "<Unsupported/></PolicyRules>")),
            draft, "root children");
        Reject(WithRules(original.Secondary.Replace("<PolicyRule Id=", "<PolicyRule xmlns=\"urn:unsupported\" Id=")),
            draft, "unsupported namespaces");
        Reject(original with { Primary = original.Primary.Replace("<Groups>", "<Groups xmlns=\"urn:unsupported\">") },
            draft, "unqualified group and rule roots");
        foreach (var invalidName in new[] { "<Name> </Name>", "<Name><Value>Nested</Value></Name>", "<Name lang=\"en\">Named</Name>" })
            Reject(original with { Primary = original.Primary.Replace("<Name>Synthetic policy group</Name>", invalidName) },
                draft, "provably in scope");

        var unrelatedGroup = new XElement(XDocument.Parse(original.Primary).Root!.Element("Group")!);
        unrelatedGroup.SetAttributeValue("Id", SecondWindowsId);
        unrelatedGroup.Element("Name")!.Value = "Unrelated group";
        duplicate.Element("Name")!.Value = "Unrelated rule";
        duplicate.Element("IncludedIdList")!.Element("GroupId")!.Value = SecondWindowsId;
        var siblings = original with
        {
            Primary = original.Primary.Replace("</Groups>", unrelatedGroup + "</Groups>"),
            Secondary = original.Secondary.Replace("</PolicyRules>", duplicate + "</PolicyRules>")
        };
        var siblingsCopy = ReviewedMediaProposal.Create(siblings, Bind(siblings, draft)).Copy;
        Require(XNode.DeepEquals(XDocument.Parse(siblings.Primary).Root!.Elements().Last(),
                    XDocument.Parse(siblingsCopy.Primary).Root!.Elements().ElementAt(1)) &&
                XNode.DeepEquals(XDocument.Parse(siblings.Secondary!).Root!.Elements().Last(),
                    XDocument.Parse(siblingsCopy.Secondary!).Root!.Elements().Last()),
            "The proposal modified an unrelated recognized group, rule reference or entry.");

        foreach (var invalidPath in new[]
        {
            draft.Identifier + "*", @"USBSTOR\MODEL-ONLY", @"USBSTOR\MALFORMED\SYNTHETIC1&0",
            @"USBSTOR\DISK&VEN_SYNTH&PROD_PRACTICE&REV_1.00\6&2E29CC38&0&000000",
            @"USB\MALFORMED\SYNTHETIC1", @"USB\VID_1234&PID_ABCD\6&2E29CC38&0&1"
        })
            Reject(original, draft with { Identifier = invalidPath, Provenance = draft.Provenance with
                { MediaEvidence = evidence with { InstancePath = invalidPath } } }, "supported serial-backed");
        Reject(original, draft with { Provenance = draft.Provenance with
            { MediaEvidence = evidence with { SerialNumber = "OTHER1234" } } }, "disagrees");
        Reject(original, draft with { Provenance = draft.Provenance with
            { MediaEvidence = evidence with { VendorId = null } } }, "from the same row");

        Reject(original, draft with { Provenance = draft.Provenance with
            { MediaEvidence = evidence with { ConflictingObservations = 1 } } }, "conflicting observations");

        var unbound = draft with { Provenance = new(draft.Provenance.PolicySha256, draft.Provenance.EvidenceSha256) };
        var changedIdentifier = draft with { Identifier = draft.Identifier.Replace("SYNTHETIC1", "SYNTHETIC2") };
        var changedMatch = draft with { Provenance = draft.Provenance with
            { MediaEvidence = evidence with { SerialNumber = "SYNTHETIC2", VendorId = "5678" } } };
        var changedCount = draft with { OtherMatches = draft.OtherMatches + 1 };
        var storedDrafts = new ProjectStore(Path.Combine(root, "unbound-reviews.dcproject"));
        storedDrafts.Create(project with { DenyDrafts = [unbound, changedIdentifier, changedMatch, changedCount,
            draft with { Operation = "Execute" }, draft with { RuleId = Guid.NewGuid().ToString("B") }] });
        foreach (var altered in storedDrafts.Load().Project.DenyDrafts)
            Reject(original, altered, "missing or inconsistent evidence binding", bind: false);

        await OpenReview();
        var preview = await OpenPreview();
        Require(Status(preview, original.Name) && Status(preview, draft.RuleId) &&
            Status(preview, "Write, AccessMask 18 (disk 2 + file system 16)") &&
            Status(preview, "PrimaryId · RemovableMediaDevices") && Status(preview, draft.Identifier) &&
            Status(preview, "VID_PID · 1234_ABCD") && Status(preview, "SerialNumberId · SYNTHETIC1") &&
            Status(preview, "1 distinct-identity same-model observations") &&
            Status(preview, "Cloned or reused hardware IDs") && Status(preview, "may still deny"), "Preview did not disclose the complete scope.");
        Click(preview, "Cancel");
        await WaitFor(() => !preview.IsVisible);
        Require(ReferenceEquals(project, session.Current), "Cancelling wrote a policy.");

        session.Update(project with { DenyDrafts = [draft with { Provenance = null }] });
        await OpenReview();
        await WaitFor(() => Status(window, "against the current policy revision"));
        Require(session.RequireProject().Policies.SequenceEqual(project.Policies), "Legacy draft wrote a policy.");
        session.Update(project);

        await OpenReview();
        preview = await OpenPreview();
        session.Update(project with { DenyDrafts = [] });
        Click(preview, "Create working copy");
        await WaitFor(() => Status(window, "reviewed draft changed"));
        Require(session.RequireProject().Policies.SequenceEqual(project.Policies), "Removing the draft during preview wrote a policy.");
        session.Update(project);

        await OpenReview();
        preview = await OpenPreview();
        session.Update(project with { Policies = project.Policies.Replace(original, original with { Primary = original.Primary + "\n" }) });
        Click(preview, "Create working copy");
        await WaitFor(() => !preview.IsVisible && Status(window, "reviewed draft changed"));
        Require(session.RequireProject().Policies.Length == project.Policies.Length, "Editing the baseline during preview wrote a policy.");
        session.Update(project);
        session.Save();

        await OpenReview();
        preview = await OpenPreview();
        session.Open(projectPath);
        Click(preview, "Create working copy");
        await WaitFor(() => !preview.IsVisible && Status(window, "reviewed draft changed"));
        Require(!session.IsDirty && session.RequireProject().Policies.SequenceEqual(project.Policies),
            "Reopening the same saved project during preview wrote a policy.");
        window.RefreshContext();

        await OpenReview();
        preview = await OpenPreview();
        Click(preview, "Create working copy");
        var comparison = await Dialog("Compare policies");
        var baseline = comparison.GetVisualDescendants().OfType<ComboBox>().Single();
        Require(baseline.SelectedItem is OfflinePolicies.PolicyChoice { Policy: var selected } && selected == original,
            "Comparison did not open with the original preselected.");
        var report = comparison.GetVisualDescendants().OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Policy comparison").Text!;
        Require(report.Contains("Added · Group") && report.Contains("Modified · Rule") &&
            report.Contains(draft.Identifier), "Comparison did not show the literal group and modified rule.");
        var current = session.RequireProject();
        var candidate = current.Policies.Single(policy => !project.Policies.Contains(policy));
        Require(candidate.Id != original.Id && current.Policies.Contains(original) &&
            current.DenyDrafts.SequenceEqual(project.DenyDrafts), "The original or reviewed draft changed.");
        var groupsBefore = XDocument.Parse(original.Primary).Root!;
        var groupsAfter = XDocument.Parse(candidate.Primary).Root!;
        var added = groupsAfter.Elements().Last();
        var literalCriteria = added.Element("DescriptorIdList")!.Elements()
            .Select(element => (element.Name.LocalName, element.Value)).ToArray();
        Require(literalCriteria.SequenceEqual(new[] { ("PrimaryId", "RemovableMediaDevices"),
            ("InstancePathId", draft.Identifier), ("VID_PID", "1234_ABCD"), ("SerialNumberId", "SYNTHETIC1") }) &&
            added.Element("MatchType")?.Value == "MatchAll", "The exception group added criteria or changed literal identity.");
        var events = await HuntingQueries.Fixtures().RunAsync(HuntingPresets.PolicyImpact, CancellationToken.None);
        Require(Matches(events.Rows[0]) && !Matches(events.Rows[1]) &&
            events.Rows[0].Value("MediaVendorId") == events.Rows[1].Value("MediaVendorId") &&
            events.Rows[0].Value("MediaProductId") == events.Rows[1].Value("MediaProductId"),
            "The comparison's literal AND criteria matched the same-model control or missed the reviewed event.");
        added.Remove();
        Require(XNode.DeepEquals(groupsBefore, groupsAfter), "Existing groups changed.");
        var rulesAfter = XDocument.Parse(candidate.Secondary!).Root!;
        var exclusion = rulesAfter.Element("PolicyRule")!.Element("ExcludedIdList")!;
        Require(exclusion.Elements().Single().Value == added.Attribute("Id")!.Value, "The rule references a different group.");
        exclusion.Remove();
        Require(XNode.DeepEquals(XDocument.Parse(original.Secondary).Root, rulesAfter), "Existing rule contents changed.");

        var parent = Directory.CreateDirectory(Path.Combine(root, "published")).FullName;
        Require(!Directory.EnumerateFileSystemEntries(parent).Any(), "The preview or comparison published files.");
        pickers.HandoffParent = parent;
        Click(comparison, "Export compared handoff");
        await WaitFor(() => Status(window, "Verified policy handoff saved"));
        var folder = Directory.GetDirectories(parent).Single();
        Require(File.Exists(Path.Combine(folder, PolicyHandoff.ManifestName)), "Explicit handoff did not publish a completion manifest.");
        window.Session.Save();
        window.Session.Open(projectPath);
        window.RefreshContext();
        Require(session.RequireProject().Policies.SequenceEqual(current.Policies) &&
            session.RequireProject().DenyDrafts.SequenceEqual(project.DenyDrafts), "Save and reopen changed the proposal or its original.");
        Console.WriteLine($"UI_FIXTURE_OK ReviewedMediaProposal {folder}");

        ProjectPolicy WithRules(string rules) => original with { Secondary = rules };

        bool Matches(HuntingRow row) => literalCriteria.All(criterion => criterion.Value == (criterion.LocalName switch
        {
            "PrimaryId" => "RemovableMediaDevices",
            "InstancePathId" => row.Value("MediaInstanceId"),
            "VID_PID" => $"{row.Value("MediaVendorId")}_{row.Value("MediaProductId")}",
            "SerialNumberId" => row.Value("MediaSerialNumber"),
            _ => null
        }));

        static ProjectDenyDraft Bind(ProjectPolicy policy, ProjectDenyDraft stored) =>
            OfflinePolicies.BindReview(stored with { Provenance = stored.Provenance! with
                { PolicySha256 = OfflinePolicies.PolicyDigest(policy) } });

        static void Reject(ProjectPolicy policy, ProjectDenyDraft stored, string message, bool bind = true)
        {
            if (bind)
                stored = Bind(policy, stored);
            try { ReviewedMediaProposal.Create(policy, stored); }
            catch (InvalidOperationException error) when (error.Message.Contains(message, StringComparison.Ordinal)) { return; }
            throw new InvalidOperationException($"Expected proposal rejection mentioning {message}.");
        }

        async Task<Window> Dialog(string title)
        {
            await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == title && candidate.IsVisible));
            return desktop.Windows.Single(candidate => candidate.Title == title && candidate.IsVisible);
        }

        async Task OpenReview()
        {
            Click(window, "View reviewed drafts");
            var review = await Dialog("Local reviewed drafts");
            review.GetVisualDescendants().OfType<ListBox>().Single().SelectedIndex = 0;
            Click(review, "Propose exception");
        }

        Task<Window> OpenPreview() => Dialog("Preview removable-media exception");
    }
}
