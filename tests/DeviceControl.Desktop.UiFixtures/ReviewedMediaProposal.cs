using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;
using DeviceControl.Desktop;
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

        Reject(original, draft with { Operation = "Read" }, "AccessMask 9");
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
        Reject(original, draft with { Identifier = "", IdentifierKind = "SerialNumber" }, "complete literal");
        Reject(original, draft with { Identifier = draft.Identifier + "*" }, "complete literal");
        Reject(original, draft with { Identifier = @"USBSTOR\MODEL-ONLY" }, "complete literal");
        Reject(original, draft with { IdentifierKind = "VendorProduct", Identifier = "1234", Product = "ABCD" }, "complete literal");

        await OpenReview();
        var preview = await OpenPreview();
        Require(Status(preview, original.Name) && Status(preview, draft.RuleId) &&
            Status(preview, "Write, AccessMask 18 (disk 2 + file system 16)") &&
            Status(preview, "PrimaryId · RemovableMediaDevices") && Status(preview, draft.Identifier) &&
            Status(preview, "Endpoint policy may still deny"), "Preview did not disclose the complete scope.");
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
        Require(added.Element("DescriptorIdList")!.Elements().Select(element => (element.Name.LocalName, element.Value))
            .SequenceEqual(new[] { ("PrimaryId", "RemovableMediaDevices"), ("InstancePathId", draft.Identifier) }) &&
            added.Element("MatchType")?.Value == "MatchAll", "The exception group added criteria or changed literal identity.");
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

        static void Reject(ProjectPolicy policy, ProjectDenyDraft stored, string message)
        {
            stored = stored with { Provenance = stored.Provenance! with { PolicySha256 = OfflinePolicies.PolicyDigest(policy) } };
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
