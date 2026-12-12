using System.Xml.Linq;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Desktop.Policies;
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

    internal void Edit(ProjectPolicy policy, PolicyItem item, PolicyEdit edit)
    {
        var project = session.RequireProject();
        var editor = Read(policy);
        var current = editor.Search(null).Single(candidate => candidate == item);
        editor.Apply(current, edit);
        var files = editor.Export(editor.Report.Format!.Value);
        var updated = policy with { Primary = files[0].Text, Secondary = files.Count == 2 ? files[1].Text : null };
        session.Update(project with { Policies = project.Policies.Replace(policy, updated) });
    }

    internal IReadOnlyList<DraftTarget> Targets(Platform? platform)
    {
        if (platform != Platform.Windows || session.Current is not { } project)
            return [];

        return Choices(platform)
            .Select(choice => new DraftTarget(choice.Label,
                new(project.Id.ToString(), choice.Policy.Id.ToString(), DevicePlatform.Windows),
                Read(choice.Policy).WindowsDenyRules.Select(item => new AffectedDenyRule(item.Id, item.Name)).ToArray()))
            .Where(target => target.Rules.Count > 0).ToArray();
    }

    internal void SaveDraft(LocalDenyDraft draft, Platform? platform)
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

        var stored = new ProjectDenyDraft(policyId, review.Rule.Id, review.Rule.ObservedPolicyName,
            review.Operation.ToString(), review.Identifier.Kind.ToString(), review.Identifier.Value,
            review.Identifier.Product, review.Selected.Source.Name, review.Selected.RowNumber,
            review.OtherObservedMatches.Count, review.RowsMissingComparableIdentifier);
        if (!project.DenyDrafts.Contains(stored))
            session.Update(project with { DenyDrafts = project.DenyDrafts.Add(stored) });
    }
}
