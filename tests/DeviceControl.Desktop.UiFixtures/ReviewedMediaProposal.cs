using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using DeviceControl.Desktop;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Desktop.Policies;
using DeviceControl.Hunting;
using DeviceControl.Projects;

internal sealed partial class FixtureApp
{
    private static async Task ExerciseReviewedMediaProposal(IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window, ScriptedPicker pickers, string root, string projectPath)
    {
        PolicyInspectionField allowRead = new("Allow", "Read");
        PolicyInspectionField allowWrite = new("Allow", "Write");
        PolicyInspectionField denyExecute = new("Deny", "Execute");
        var item = new PolicyItem(PolicyItemKind.Rule, 0, FirstWindowsId, "Entry order fixture");
        var before = new PolicyDetail(item, false, null, null, "before", [allowRead, denyExecute, allowWrite]);
        string FormatChange(params PolicyInspectionField[] inspection) =>
            PolicyComparisonWindow.Format(new([new(PolicyChangeKind.Modified, before,
                before with { Payload = "after", Inspection = inspection })], false, true));
        Require(FormatChange(allowWrite, denyExecute, allowRead).Contains(
                "Allow: [1] Read / [2] Write → [1] Write / [2] Read", StringComparison.Ordinal) &&
            FormatChange(allowRead, allowWrite, denyExecute).Contains(
                "Inspected fields appear in a different order.", StringComparison.Ordinal) &&
            FormatChange(allowRead, denyExecute, allowWrite).Contains(
                "Source differs. Review the original fields", StringComparison.Ordinal),
            "Comparison did not distinguish repeated values, relative field order and source-only changes.");
        var renamed = before with { Item = item with { Name = "Renamed rule" }, Payload = "after" };
        var renameReport = PolicyComparisonWindow.Format(new([new(PolicyChangeKind.Modified, before, renamed)], false, true));
        Require(renameReport.Contains("Name: Entry order fixture → Renamed rule", StringComparison.Ordinal) &&
            !renameReport.Contains("Full item details", StringComparison.Ordinal) &&
            !renameReport.Contains("Source differs.", StringComparison.Ordinal),
            "A rename with unchanged inspected fields was repeated or described as a source-only difference.");
        Require(!FormatChange(allowRead, denyExecute, allowWrite).Contains("Full item details", StringComparison.Ordinal) &&
            FormatChange(allowWrite, denyExecute, allowRead).Contains("Full item details", StringComparison.Ordinal),
            "Comparison repeated a source-only change or omitted changed field details.");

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
        Reject(original with { Primary = original.Primary.Replace("<PolicyGroups>", "<PolicyGroups Mode=\"unsupported\">") },
            draft, "root attributes");
        Reject(WithRules(original.Secondary.Replace("</PolicyRules>", "<Unsupported/></PolicyRules>")),
            draft, "root children");
        Reject(WithRules(original.Secondary.Replace("<PolicyRule Id=", "<PolicyRule xmlns=\"urn:unsupported\" Id=")),
            draft, "unsupported namespaces");
        Reject(original with { Primary = original.Primary.Replace("<PolicyGroups>", "<PolicyGroups xmlns=\"urn:unsupported\">") },
            draft, "unqualified group and rule roots");
        foreach (var invalidName in new[] { "<Name> </Name>", "<Name><Value>Nested</Value></Name>", "<Name lang=\"en\">Named</Name>" })
            Reject(original with { Primary = original.Primary.Replace("<Name>Synthetic policy group</Name>", invalidName) },
                draft, "provably in scope");

        var legacyPrimary = original.Primary.Replace("PolicyGroups", "Groups")
            .Replace(" Type=\"Device\"", "").Replace("<Groups>", "<Groups>\n  <!-- Imported group -->");
        var legacy = original with { Primary = legacyPrimary };
        var legacyCopy = ReviewedMediaProposal.Create(legacy, Bind(legacy, draft));
        var legacyRoot = XDocument.Parse(legacy.Primary).Root!;
        var convertedRoot = XDocument.Parse(legacyCopy.Copy.Primary).Root!;
        Require(legacyCopy.Preview.Contains("PolicyGroups root in place of Groups") &&
            legacy.Primary == legacyPrimary && legacyRoot.Name == "Groups" && convertedRoot.Name == "PolicyGroups" &&
            (string?)convertedRoot.Elements().Last().Attribute("Type") == "Device",
            "The proposal did not disclose and confine legacy Groups normalization to the detached copy.");
        convertedRoot.Elements().Last().Remove();
        convertedRoot.Name = "Groups";
        Require(XNode.DeepEquals(legacyRoot, convertedRoot) &&
            OfflinePolicies.Read(legacy).Export(DeviceControl.Desktop.Policies.PolicyFileFormat.WindowsXmlPair)[0]
                .Text.StartsWith("<Groups>", StringComparison.Ordinal),
            "Legacy normalization changed existing group nodes or general policy export.");

        var unrelatedGroup = new XElement(XDocument.Parse(original.Primary).Root!.Element("Group")!);
        unrelatedGroup.SetAttributeValue("Id", SecondWindowsId);
        unrelatedGroup.Element("Name")!.Value = "Unrelated group";
        duplicate.Element("Name")!.Value = "Unrelated rule";
        duplicate.Element("IncludedIdList")!.Element("GroupId")!.Value = SecondWindowsId;
        var siblings = original with
        {
            Primary = original.Primary.Replace("</PolicyGroups>", unrelatedGroup + "</PolicyGroups>"),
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
        var summary = preview.GetVisualDescendants().OfType<TextBlock>()
            .Single(label => label.Text?.Contains("Reviewed result:", StringComparison.Ordinal) == true);
        Require(!summary.GetVisualAncestors().OfType<ScrollViewer>().Any() &&
            summary.Text!.Contains("0 repeat observations on the same endpoint, 1 distinct-identity same-model observations, " +
                "0 conflicts, 1 incomplete.", StringComparison.Ordinal) && summary.Bounds.Height > 0,
            "The observation counts must be visible without scrolling.");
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
        await ConfirmStalePreview(preview);
        Require(session.RequireProject().Policies.SequenceEqual(project.Policies), "Removing the draft during preview wrote a policy.");
        session.Update(project);

        await OpenReview();
        preview = await OpenPreview();
        session.Update(project with { Policies = project.Policies.Replace(original, original with { Primary = original.Primary + "\n" }) });
        await ConfirmStalePreview(preview);
        Require(session.RequireProject().Policies.Length == project.Policies.Length, "Editing the baseline during preview wrote a policy.");
        session.Update(project);
        session.Save();

        await OpenReview();
        preview = await OpenPreview();
        session.Open(projectPath);
        await ConfirmStalePreview(preview);
        Require(!session.IsDirty && session.RequireProject().Policies.SequenceEqual(project.Policies),
            "Reopening the same saved project during preview wrote a policy.");
        window.RefreshContext();

        // Save a conflicting rerun while the preview is visible. It has a changed query
        // and changed media fields, so only the stable event key can link the two reviews.
        await OpenReview();
        preview = await OpenPreview();
        var events = await HuntingQueries.Fixtures().RunAsync(HuntingPresets.PolicyImpact, CancellationToken.None);
        var workflows = new OfflinePolicies(session);
        var target = workflows.Targets(Platform.Windows).Single();
        var source = events.Source with { Query = events.Source.Query with { Query = events.Source.Query.Query + "\n| take 10" } };
        var changed = JsonNode.Parse(events.Rows[0].Raw.GetRawText())!;
        changed["mediaSerialNumber"] = "RERUN4321";
        changed["mediaVendorId"] = "9999";
        changed["mediaInstanceId"] = draft.Identifier.Replace("SYNTHETIC1", "RERUN4321");
        var rerunSelected = events.Rows[0] with { Source = source, Raw = JsonSerializer.SerializeToElement(changed) };
        changed["deviceId"] = "conflicting-endpoint";
        var collision = rerunSelected with { RowNumber = 4, Raw = JsonSerializer.SerializeToElement(changed) };
        var rerun = events with { Source = source, Rows = Array.AsReadOnly(new[] { rerunSelected, collision }) };
        var contradictory = DenyDraftPreview.Create(rerun, rerunSelected.RowNumber, target.Target, target.Rules.Single(),
            DeniedOperation.Write);
        Require(contradictory.MediaReview.Status == UsbStorReviewStatus.ConflictingObservations &&
            workflows.SaveDraft(contradictory.Confirm(true), Platform.Windows), "The conflicting rerun was not recorded.");
        var history = session.RequireProject();
        var conflict = history.DenyDrafts[1];
        Require(draft.Provenance.EventSha256 is { Length: 64 } && conflict.Provenance?.EventSha256 == draft.Provenance.EventSha256 &&
            conflict.Provenance.EvidenceSha256 != draft.Provenance.EvidenceSha256 && conflict.Identifier != draft.Identifier,
            "The event correlation did not survive the changed query and media fields.");
        Click(preview, "Create working copy");
        await WaitFor(() => !preview.IsVisible && Status(window, "saved review records conflicting"));
        Require(session.RequireProject().Policies.SequenceEqual(project.Policies), "A conflict recorded during preview did not block the write.");

        session.Save();
        File.Copy(projectPath, Path.Combine(root, "conflicting-review-history.dcproject"));
        session.Open(projectPath);
        window.RefreshContext();
        Require(session.RequireProject().DenyDrafts.SequenceEqual(history.DenyDrafts), "Conflict history did not survive reopen.");
        await OpenReview();
        await WaitFor(() => Status(window, "saved review records conflicting"));
        Require(session.RequireProject().Policies.SequenceEqual(project.Policies), "Selecting the older review after reopen created a policy.");

        // A different event and query still conflict when they refer to the same corroborated path.
        var originalIdentity = JsonNode.Parse(events.Rows[0].Raw.GetRawText())!;
        originalIdentity["reportId"] = 900;
        var differentEvent = rerunSelected with { Raw = JsonSerializer.SerializeToElement(originalIdentity) };
        originalIdentity["deviceId"] = "conflicting-endpoint";
        var differentPeer = collision with { Raw = JsonSerializer.SerializeToElement(originalIdentity) };
        session.Update(project);
        var differentResult = rerun with { Rows = Array.AsReadOnly(new[] { differentEvent, differentPeer }) };
        var differentReview = DenyDraftPreview.Create(differentResult, differentEvent.RowNumber, target.Target,
            target.Rules.Single(), DeniedOperation.Write);
        Require(workflows.SaveDraft(differentReview.Confirm(true), Platform.Windows), "The conflicting identity on a different event was not recorded.");
        var otherConflict = session.RequireProject().DenyDrafts[1];
        Require(otherConflict.Provenance?.EventSha256 != draft.Provenance.EventSha256 && otherConflict.Identifier == draft.Identifier,
            "The cross-query collision fixture did not isolate the matching literal identity.");
        await OpenReview();
        await WaitFor(() => Status(window, "saved review records conflicting"));
        Require(session.RequireProject().Policies.SequenceEqual(project.Policies), "A cross-query identity collision wrote a copy.");

        // Two individually corroborated reviews can contradict one another across result sets.
        session.Update(project);
        var repeatEvent = events.Rows[0] with { Source = source };
        var repeatResult = rerun with { Rows = Array.AsReadOnly(new[] { repeatEvent }) };
        var repeatedReview = DenyDraftPreview.Create(repeatResult, repeatEvent.RowNumber, target.Target,
            target.Rules.Single(), DeniedOperation.Write);
        Require(workflows.SaveDraft(repeatedReview.Confirm(true), Platform.Windows), "The repeat review was not recorded.");
        for (int index = 0; index < 2; index++)
        {
            await OpenReview(index);
            preview = await OpenPreview();
            Click(preview, "Cancel");
            await WaitFor(() => !preview.IsVisible);
        }

        session.Update(project);
        var differentTupleResult = rerun with { Rows = Array.AsReadOnly(new[] { rerunSelected }) };
        var differentTupleReview = DenyDraftPreview.Create(differentTupleResult, rerunSelected.RowNumber, target.Target,
            target.Rules.Single(), DeniedOperation.Write);
        Require(workflows.SaveDraft(differentTupleReview.Confirm(true), Platform.Windows), "The distinct tuple review was not recorded.");
        var tupleHistory = session.RequireProject().DenyDrafts;
        Require(tupleHistory.Length == 2 && tupleHistory.All(item => OfflinePolicies.HasReviewBinding(item) &&
            item.Provenance is { MediaEvidence: { ConflictingObservations: 0, Status: nameof(UsbStorReviewStatus.Corroborated) } } &&
            item.Provenance.EventSha256 == draft.Provenance.EventSha256) &&
            tupleHistory[0].Identifier != tupleHistory[1].Identifier,
            "The cross-result fixture must contain two bound, individually corroborated tuples for the same event.");
        session.Save();
        File.Copy(projectPath, Path.Combine(root, "contradictory-tuples.dcproject"));
        session.Open(projectPath);
        window.RefreshContext();
        Require(session.RequireProject().DenyDrafts.SequenceEqual(tupleHistory), "The two corroborated reviews did not survive reopen.");
        for (int index = 0; index < 2; index++)
        {
            window.Report("Checking saved review history");
            await OpenReview(index);
            await WaitFor(() => Status(window, "saved review records conflicting"));
            Require(session.RequireProject().Policies.SequenceEqual(project.Policies) &&
                !desktop.Windows.Any(dialog => dialog.Title == "Preview removable-media exception" && dialog.IsVisible),
                "A corroborated review with a contradictory saved tuple reached the preview or wrote a policy.");
        }

        session.Update(project);
        session.Save();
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
        var changeSummary = comparison.GetVisualDescendants().OfType<TextBlock>()
            .Single(label => label.Text == "Exported files differ · 1 added · 1 modified");
        var exclusionLine = report.IndexOf("Excluded groups: (none) → ", StringComparison.Ordinal);
        Require(!changeSummary.GetVisualAncestors().OfType<ScrollViewer>().Any() &&
            exclusionLine >= 0 && exclusionLine < report.IndexOf("Full item details", StringComparison.Ordinal),
            "The comparison hid the new exclusion below the full item details.");
        var current = session.RequireProject();
        var candidate = current.Policies.Single(policy => !project.Policies.Contains(policy));
        Require(candidate.Id != original.Id && current.Policies.Contains(original) &&
            current.DenyDrafts.SequenceEqual(project.DenyDrafts), "The original or reviewed draft changed.");
        var groupsBefore = XDocument.Parse(original.Primary).Root!;
        var groupsAfter = XDocument.Parse(candidate.Primary).Root!;
        var added = groupsAfter.Elements().Last();
        var literalCriteria = added.Element("DescriptorIdList")!.Elements()
            .Select(element => (element.Name.LocalName, element.Value)).ToArray();
        Require(groupsBefore.Name == "PolicyGroups" && groupsBefore.Elements().Single().Attribute("Type")?.Value == "Device" &&
            groupsAfter.Name == "PolicyGroups" && added.Attribute("Type")?.Value == "Device",
            "The sample and exported proposal must use the documented Windows group root and explicit Device type.");
        Require(literalCriteria.SequenceEqual(new[] { ("PrimaryId", "RemovableMediaDevices"),
            ("InstancePathId", draft.Identifier), ("VID_PID", "1234_ABCD"), ("SerialNumberId", "SYNTHETIC1") }) &&
            added.Element("MatchType")?.Value == "MatchAll", "The exception group added criteria or changed literal identity.");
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
        var handoffReport = File.ReadAllText(Path.Combine(folder, PolicyHandoff.ReportName));
        Require(handoffReport.Contains("Excluded group references changed (1 added, 0 removed).", StringComparison.Ordinal) &&
            !handoffReport.Contains("Included group references changed", StringComparison.Ordinal) &&
            !handoffReport.Contains(draft.Identifier, StringComparison.Ordinal) &&
            !handoffReport.Contains("SYNTHETIC1", StringComparison.Ordinal),
            "The recipient report did not explain the new exclusion without revealing the device identity.");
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

        async Task OpenReview(int index = 0)
        {
            Click(window, "View reviewed drafts");
            var review = await Dialog("Local reviewed drafts");
            var list = review.GetVisualDescendants().OfType<ListBox>().Single();
            var propose = review.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "Propose exception"));
            await WaitFor(() => list.ContainerFromIndex(index) is not null);
            var evidence = list.ContainerFromIndex(index)!.GetVisualDescendants()
                .OfType<SelectableTextBlock>().Single();
            Require(!propose.IsEnabled, "The proposal action started enabled without a selected draft.");
            using var mouse = new Pointer(1, PointerType.Mouse, true);
            var point = evidence.TranslatePoint(new Point(8, 8), review)!.Value;
            evidence.RaiseEvent(new PointerPressedEventArgs(evidence, mouse, review, point, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            Require(list.SelectedIndex == index && propose.IsEnabled,
                "Pressing the reviewed draft evidence text did not select its row and enable the proposal.");
            Click(review, "Propose exception");
        }

        async Task ConfirmStalePreview(Window stalePreview)
        {
            // Wait for this dialog's rejection rather than a status from an earlier dialog.
            window.Report("");
            Click(stalePreview, "Create working copy");
            await WaitFor(() => !stalePreview.IsVisible && Status(window, "reviewed draft changed"));
        }

        Task<Window> OpenPreview() => Dialog("Preview removable-media exception");
    }
}
