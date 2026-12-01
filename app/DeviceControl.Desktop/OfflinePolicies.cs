using System.Xml.Linq;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Desktop.Policies;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class OfflinePolicies(ProjectSession session)
{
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

        return project.Policies.Where(policy => policy.Platform == platform)
            .Select(policy => new DraftTarget(policy.Name,
                new(project.Id.ToString(), policy.Id.ToString(), DevicePlatform.Windows), DenyRules(Read(policy))))
            .Where(target => target.Rules.Count > 0).ToArray();
    }

    private static AffectedDenyRule[] DenyRules(PolicyEditorService editor) =>
        !editor.Report.CanExport ? [] : editor.Search(null).Where(item => item.Kind == PolicyItemKind.Rule &&
            !string.IsNullOrWhiteSpace(item.Name) && XElement.Parse(editor.Read(item).Payload).Elements("Entry")
                .Any(entry => (string?)entry.Element("Type") == "Deny"))
            .Select(item => new AffectedDenyRule(item.Id, item.Name)).ToArray();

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
        var mask = review.Operation switch { DeniedOperation.Read => 9, DeniedOperation.Write => 18, DeniedOperation.Execute => 36, _ => 0 };
        if (!XElement.Parse(editor.Read(rule).Payload).Elements("Entry").Any(entry =>
                (string?)entry.Element("Type") == "Deny" &&
                int.TryParse((string?)entry.Element("AccessMask"), out var access) && (access & mask) != 0))
            throw new InvalidOperationException("The selected rule has no deny entry for the reviewed operation.");

        var stored = new ProjectDenyDraft(policyId, review.Rule.Id, review.Rule.ObservedPolicyName,
            review.Operation.ToString(), review.Identifier.Kind.ToString(), review.Identifier.Value,
            review.Identifier.Product, review.Selected.Source.Name, review.Selected.RowNumber,
            review.OtherObservedMatches.Count, review.RowsMissingComparableIdentifier);
        if (!project.DenyDrafts.Contains(stored))
            session.Update(project with { DenyDrafts = project.DenyDrafts.Add(stored) });
    }
}
