using System.Globalization;
using System.Text.Json;
using System.Security.Cryptography;
using System.Xml.Linq;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Desktop.Policies;
using DeviceControl.Formats.MacOS;
using DeviceControl.Formats.Windows;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class OfflinePolicies(ProjectSession session)
{
    internal sealed record PolicyChoice(ProjectPolicy Policy, string Label)
    {
        public override string ToString() => Label;
    }

    internal PolicyChoice[] Choices(Platform? platform)
    {
        if (session.Current is not { } project)
            return [];

        var policies = project.Policies.Where(policy => policy.Platform == platform).ToArray();
        var names = policies.ToLookup(policy => policy.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var labels = names.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return policies.Select(policy =>
        {
            var name = policy.Name.Trim();
            if (names[name].Count() == 1)
                return new PolicyChoice(policy, name);

            var prefix = policy.Id.ToString()[..8];
            var label = $"[{prefix}] {name}";
            for (var index = 2; !labels.Add(label); index++)
                label = $"[{prefix}-{index}] {name}";
            return new PolicyChoice(policy, label);
        }).ToArray();
    }

    internal PolicyChoice[] ComparisonBaselines(ProjectPolicy candidate)
    {
        var baselines = new List<PolicyChoice>();
        foreach (var choice in Choices(candidate.Platform))
        {
            if (choice.Policy.Id == candidate.Id || choice.Policy.Format != candidate.Format)
                continue;

            try
            {
                if (Read(choice.Policy).Report.CanExport)
                    baselines.Add(choice);
            }
            catch (Exception)
            {
                // Unreadable copies remain available in the Policies view for inspection.
            }
        }
        return baselines.ToArray();
    }

    internal static PolicyEditorService Read(ProjectPolicy policy)
    {
        var editor = new PolicyEditorService(policy.Platform == Platform.Windows ? PolicyPlatform.Windows : PolicyPlatform.MacOS);
        if (!Enum.TryParse<PolicyFileFormat>(policy.Format, out var format))
            throw new FormatException("Unsupported project policy format.");
        editor.Import(format, policy.Primary, policy.Secondary);
        return editor;
    }

    internal ProjectPolicy Import(Platform platform, PolicyFileFormat format, string name, string primary, string? secondary)
    {
        var project = session.RequireProject();
        var policy = new ProjectPolicy(Guid.NewGuid(), name, platform, format.ToString(), primary, secondary);
        Read(policy);
        session.Update(project with { Policies = project.Policies.Add(policy) });
        return policy;
    }

    internal ProjectPolicy CreateWindowsStarter()
    {
        var (groups, rules) = WindowsPolicy.CreateRemovableMediaWriteBlock().Export();
        return Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Removable media write block", groups, rules);
    }

    internal ProjectPolicy CreateMacStarter() =>
        Import(Platform.MacOS, PolicyFileFormat.MacJson, "Removable media write block",
            MacPolicy.CreateRemovableMediaWriteBlock().Export(), null);

    internal void Edit(ProjectPolicy policy, PolicyItem item, PolicyEdit edit)
    {
        var project = session.RequireProject();
        var editor = Read(policy);
        var current = editor.Search(null).Single(candidate => candidate == item);
        editor.Apply(current, edit);
        var format = editor.Report.Format!.Value;
        var files = editor.Export(format);
        var updated = (format, current.Kind) switch
        {
            (PolicyFileFormat.WindowsXmlPair, PolicyItemKind.Group) => policy with { Primary = files[0].Text },
            (PolicyFileFormat.WindowsXmlPair, PolicyItemKind.Rule) => policy with { Secondary = files[1].Text },
            _ => policy with { Primary = files[0].Text, Secondary = null }
        };
        session.Update(project with { Policies = project.Policies.Replace(policy, updated) });
    }

    internal string AddInventoryGroup(ProjectPolicy policy, string name, WindowsInventoryMatch match)
    {
        var project = session.RequireProject();
        var editor = Read(policy);
        var id = editor.AddWindowsInventoryGroup(name, match);
        var groups = editor.Export(PolicyFileFormat.WindowsXmlPair)[0];
        var updated = policy with { Primary = groups.Text };
        session.Update(project with { Policies = project.Policies.Replace(policy, updated) });
        return id;
    }

    internal IReadOnlyList<DraftTarget> Targets(Platform? platform)
    {
        if (platform != Platform.Windows || session.Current is not { } project)
            return [];

        var targets = new List<DraftTarget>();
        foreach (var (policy, label) in Choices(platform))
        {
            PolicyEditorService editor;
            try { editor = Read(policy); }
            catch (Exception error) when (error is FormatException or ArgumentException or System.Xml.XmlException)
            {
                // The Policies view still shows this copy and its import error.
                continue;
            }
            if (editor.WindowsDenyRules.Count > 0)
                targets.Add(new(label, new(project.Id.ToString(), policy.Id.ToString(), DevicePlatform.Windows)
                    { PolicySha256 = PolicyDigest(policy) },
                    editor.WindowsDenyRules.Select(item => new AffectedDenyRule(item.Id, item.Name)).ToArray()));
        }
        return targets;
    }

    // BinaryWriter length-prefixes UTF-8 strings. Keep null distinct from an empty payload.
    private static string Digest(params string?[] fields)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        foreach (var field in fields)
        {
            writer.Write(field is not null);
            if (field is not null)
                writer.Write(field);
        }
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
    }

    internal static string PolicyDigest(ProjectPolicy policy) =>
        Digest(policy.Platform.ToString(), policy.Format, policy.Primary, policy.Secondary);

    internal static string EvidenceDigest(HuntingRow row)
    {
        var query = row.Source.Query;
        var timestamp = row.Value("Timestamp");
        var device = row.Value("DeviceId");
        var report = row.Value("ReportId");
        // Custom queries can omit the event key. Use the selected row in memory as a fallback.
        return string.IsNullOrWhiteSpace(timestamp) || string.IsNullOrWhiteSpace(device) || string.IsNullOrWhiteSpace(report)
            ? Digest(query.Query, query.Timespan, row.Raw.GetRawText())
            : Digest(query.Query, query.Timespan, timestamp, device, report);
    }

    private static string? StableEventDigest(HuntingRow row)
    {
        var endpoint = UniqueField("DeviceId");
        var time = UniqueField("Timestamp");
        var report = UniqueField("ReportId");
        if (endpoint is not { ValueKind: JsonValueKind.String } device ||
            device.GetString() is not { Length: > 0 } deviceId || deviceId != deviceId.Trim() ||
            time is not { ValueKind: JsonValueKind.String } timestamp ||
            !DateTimeOffset.TryParseExact(timestamp.GetString(), "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var observed) ||
            timestamp.GetString() is not { } timestampText ||
            !(timestampText.EndsWith('Z') || timestampText.Length >= 6 && timestampText[^6] is '+' or '-') ||
            report is not { } reportId ||
            !long.TryParse(reportId.ValueKind == JsonValueKind.String ? reportId.GetString() : reportId.GetRawText(),
                NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return null;
        return Digest("hunting-event-v1", deviceId.ToUpperInvariant(),
            observed.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), id.ToString(CultureInfo.InvariantCulture));

        JsonElement? UniqueField(string name)
        {
            var matches = row.Raw.EnumerateObject()
                .Where(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0].Value : null;
        }
    }

    private static string? ReviewBinding(ProjectDenyDraft draft)
    {
        if (draft.Provenance is not { MediaEvidence: { } media } proof)
            return null;

        // This is a versioned consistency check within the local project, with no authentication claim.
        var binding = Digest("reviewed-media-v1", proof.PolicySha256, proof.EvidenceSha256,
            draft.PolicyId.ToString("D"), draft.RuleId, draft.ObservedPolicyName, draft.Operation,
            draft.IdentifierKind, draft.Identifier, draft.Product, draft.Source,
            FormattableString.Invariant($"{draft.RowNumber}/{draft.OtherMatches}/{draft.MissingIdentifiers}"),
            media.InstancePath, media.SerialNumber, media.VendorId, media.ProductId, media.Status,
            FormattableString.Invariant($"{media.RepeatedObservations}/{media.SameModelObservations}/{media.ConflictingObservations}/{media.IncompleteObservations}"));
        return proof.EventSha256 is null ? binding : Digest("reviewed-media-v2", binding, proof.EventSha256);
    }

    internal static bool HasReviewBinding(ProjectDenyDraft draft) =>
        draft.Provenance?.ReviewBindingSha256 is { Length: 64 } binding && binding == ReviewBinding(draft);

    internal static ProjectDenyDraft BindReview(ProjectDenyDraft draft) =>
        draft with { Provenance = draft.Provenance! with { ReviewBindingSha256 = ReviewBinding(draft) } };

    internal bool SaveDraft(LocalDenyDraft draft, Platform? platform)
    {
        var review = draft.Review;
        var project = session.RequireProject();
        if (!Targets(platform).Any(target => target.Target == review.Target && target.Rules.Contains(review.Rule)))
            throw new InvalidOperationException("The draft target changed. Reload targets and review the draft again.");
        var policyId = Guid.Parse(review.Target.PolicyId);
        var policy = project.Policies.Single(item => item.Id == policyId);
        var editor = Read(policy);
        var rule = editor.Search(null).Single(item => item.Kind == PolicyItemKind.Rule && item.Id == review.Rule.Id);
        var mask = review.Operation switch { DeniedOperation.Read => 9u, DeniedOperation.Write => 18u, DeniedOperation.Execute => 36u, _ => 0u };
        if (!XElement.Parse(editor.Read(rule).Payload).Elements("Entry").Any(entry =>
                WindowsPolicy.ReadEntryType(entry) == "Deny" &&
                WindowsPolicy.ReadAccessMask(entry) is { } access && (access & mask) != 0))
            throw new InvalidOperationException("The selected rule has no deny entry for the reviewed operation.");

        var evidence = review.MediaReview;
        var media = evidence.Media;
        var stored = new ProjectDenyDraft(policyId, review.Rule.Id, review.Rule.ObservedPolicyName,
            review.Operation.ToString(), review.Identifier.Kind.ToString(), review.Identifier.Value,
            review.Identifier.Product, review.Selected.Source.Name, review.Selected.RowNumber,
            review.OtherObservedMatches.Count, review.RowsMissingComparableIdentifier)
        {
            Provenance = new(review.Target.PolicySha256!, EvidenceDigest(review.Selected))
            {
                EventSha256 = StableEventDigest(review.Selected),
                MediaEvidence = new(media.InstancePath, media.SerialNumber, media.VendorId, media.ProductId,
                    evidence.Status.ToString(), evidence.RepeatedObservations, evidence.SameModelObservations,
                    evidence.ConflictingObservations, evidence.IncompleteObservations)
            }
        };
        // Result ordering and request IDs can change across runs of the same query.
        if (project.DenyDrafts.Any(existing => existing == BindReview(stored with { RowNumber = existing.RowNumber })))
            return false;
        session.Update(project with { DenyDrafts = project.DenyDrafts.Add(BindReview(stored)) });
        return true;
    }
}
