using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DeviceControl.Graph;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop.Hunting;

public partial class HuntingEditor : UserControl
{
    private const int PageSize = 100;
    private readonly HuntingEditorOptions options;
    private readonly GraphHuntingClient fixtures = HuntingQueries.Fixtures();
    private readonly GraphHuntingClient? reader;
    private readonly Project fixtureProject = Project.Create("Fixture project");
    private readonly List<LocalDenyDraft> fixtureDrafts = [];
    private CancellationTokenSource? operation;
    private HuntingResult? result;
    private HuntingRow[] filtered = [];
    private DenyDraftPreview? draft;
    private int page;

    private bool FixtureMode => SourceBox.SelectedIndex == 0;
    private bool FixtureDraftMode => FixtureMode && options.GetDraftTargets is null && options.SaveDraftAsync is null;
    private HuntingRow? SelectedRow => (RowsBox.SelectedItem as RowItem)?.Row;

    public HuntingEditor() : this(null) { }

    public HuntingEditor(HuntingEditorOptions? options)
    {
        this.options = options ?? new();
        if (this.options.ReadTransport is { } transport)
            reader = new(transport);

        InitializeComponent();
        SourceBox.ItemsSource = reader is null ? new[] { "Embedded fixtures" } :
            new[] { "Embedded fixtures", "Graph read" };
        SourceBox.SelectedIndex = 0;
        OperationBox.ItemsSource = Enum.GetValues<DeniedOperation>();
        PlatformBox.ItemsSource = Enum.GetValues<Platform>();

        SourceBox.SelectionChanged += (_, _) => ChangeSource();
        DiscoveryButton.Click += (_, _) => SetPreset(HuntingPresets.Discovery);
        ImpactButton.Click += (_, _) => SetPreset(HuntingPresets.PolicyImpact);
        RunButton.Click += async (_, _) => await RunQueryAsync();
        CancelButton.Click += (_, _) => operation?.Cancel();
        FilterColumn.SelectionChanged += (_, _) => ApplyFilter();
        FilterText.TextChanged += (_, _) => ApplyFilter();
        PreviousButton.Click += (_, _) => ShowPage(page - 1);
        NextButton.Click += (_, _) => ShowPage(page + 1);
        RowsBox.SelectionChanged += (_, _) => ShowSelection();
        CsvButton.Click += async (_, _) => await ExportAsync();
        TargetsButton.Click += (_, _) => LoadTargets();
        TargetBox.SelectionChanged += (_, _) => ShowRules();
        RuleBox.SelectionChanged += (_, _) => ResetDraft();
        OperationBox.SelectionChanged += (_, _) => ResetDraft();
        ConfirmBox.IsCheckedChanged += (_, _) => UpdateActions();
        DraftPreviewButton.Click += (_, _) => ReviewDraft();
        SaveDraftButton.Click += async (_, _) => await SaveDraftAsync();
        PlatformBox.SelectionChanged += (_, _) =>
        {
            CandidateStatus.Text = "";
            UpdateActions();
        };
        CandidateButton.Click += async (_, _) => await PreviewCandidateAsync();
        DetachedFromVisualTree += (_, _) => operation?.Cancel();

        SetPreset(HuntingPresets.Discovery);
        ChangeSource();
    }

    private void SetPreset(HuntingQuery preset)
    {
        QueryBox.Text = preset.Query;
        IntervalBox.Text = preset.Timespan;
    }

    private void ChangeSource()
    {
        AvailabilityText.Text = FixtureMode
            ? "Embedded fixtures support the unchanged Discovery and Policy impact presets."
            : "Graph read is enabled. Run query sends the KQL and interval to the configured tenant read transport. The browser fallback can prompt for sign-in. Select Embedded fixtures to disable Graph reads.";
        ClearResult();
        QueryStatus.Text = "";
    }

    private void ClearResult()
    {
        result = null;
        filtered = [];
        RowsBox.ItemsSource = null;
        RowDetails.Text = "";
        CoverageText.Text = "";
        ExportStatus.Text = "";
        TargetBox.ItemsSource = null;
        OperationBox.SelectedIndex = -1;
        PlatformBox.SelectedIndex = -1;
        CandidateStatus.Text = "";
        ResetDraft();
        UpdateActions();
    }

    private async Task RunQueryAsync()
    {
        ClearResult();
        HuntingQuery query;
        try
        {
            query = HuntingQueries.Parse(QueryBox.Text ?? "", IntervalBox.Text ?? "");
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            QueryStatus.Text = "Enter KQL and a positive ISO 8601 duration or ordered start/end timestamps with offsets.";
            return;
        }

        if (FixtureMode && query != HuntingPresets.Discovery && query != HuntingPresets.PolicyImpact)
        {
            QueryStatus.Text = "This query has no embedded fixture. Load a preset or select a configured Graph read transport.";
            return;
        }

        var client = FixtureMode ? fixtures : reader!;
        QueryStatus.Text = "Running query…";
        await PerformAsync(QueryStatus, "The hunting request failed.", async token =>
        {
            var response = await Task.Run(() => client.RunAsync(query, token), token);
            token.ThrowIfCancellationRequested();
            result = response;
            var requestId = response.Source.RequestId is { Length: > 0 } id ? $" · Request {id}" : "";
            QueryStatus.Text = $"{response.Source.Name} · {response.Coverage.ReturnedRows:N0} returned{requestId}";
            var limit = response.Coverage.ReachedRowLimit ? "The service row limit was reached. " : "";
            var source = FixtureMode ? "Synthetic sample data. " : "";
            CoverageText.Text = $"{source}Interval used: {query.Timespan ?? "omitted"}. {limit}{HuntingCoverage.Qualification}";
            FilterColumn.ItemsSource = response.Schema.Select(column => column.Name).ToArray();
            FilterColumn.SelectedIndex = response.Schema.Count > 0 ? 0 : -1;
            FilterText.Text = "";
            ApplyFilter();
        });
    }

    private ResultFilter[] CurrentFilters() =>
        FilterColumn.SelectedItem is string column && FilterText.Text is { Length: > 0 } text
            ? [new(column, text)]
            : [];

    private void ApplyFilter()
    {
        if (result is null)
            return;
        filtered = result.Filter(CurrentFilters()).ToArray();
        ExportStatus.Text = "";
        ShowPage(0);
    }

    private void ShowPage(int index)
    {
        page = index;
        var start = page * PageSize;
        var items = filtered.Skip(start).Take(PageSize).Select(row => new RowItem(row, RowLabel(row))).ToArray();
        RowsBox.SelectedIndex = -1;
        RowsBox.ItemsSource = items;
        PageText.Text = items.Length == 0 ? "0 matching rows" :
            $"{start + 1:N0}–{start + items.Length:N0} of {filtered.Length:N0} matching rows";
        UpdateActions();
    }

    private static string RowLabel(HuntingRow row)
    {
        string[] fields = ["Timestamp", "DeviceName", "ActionType", "RemovableStoragePolicyVerdict", "MediaName"];
        var parts = fields.Select(row.Value).Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Length > 120 ? value[..120] + "…" : value);
        return string.Join("  ·  ", new[] { $"Row {row.RowNumber:N0}" }.Concat(parts));
    }

    private void ShowSelection()
    {
        RowDetails.Text = SelectedRow is { } row && result is { } current
            ? string.Join(Environment.NewLine, current.Schema.Select(column => $"{column.Name}: {row.Value(column.Name)}"))
            : "";
        CandidateStatus.Text = "";
        ResetDraft();
    }

    private async Task ExportAsync()
    {
        if (result is not { } current || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } storage)
            return;
        var filters = CurrentFilters();
        if (current.Schema.Any(column => HuntingResults.IsCsvSourceHeader(column.Name)))
        {
            ExportStatus.Text = "This schema contains a reserved CSV header.";
            return;
        }

        await PerformAsync(ExportStatus, "CSV export failed.", async token =>
        {
            using var file = await storage.SaveFilePickerAsync(new()
            {
                Title = "Export filtered hunting rows",
                SuggestedFileName = "hunting-results.csv",
                DefaultExtension = "csv",
                FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
            });
            if (file is null)
            {
                ExportStatus.Text = "CSV export canceled.";
                return;
            }

            await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                await using var stream = await file.OpenWriteAsync();
                if (stream.CanSeek)
                    stream.SetLength(0);
                await using var writer = new StreamWriter(stream);
                current.WriteCsv(writer, filters);
            }, token);
            ExportStatus.Text = "Filtered rows exported.";
        }, canCancel: false);
    }

    private void LoadTargets()
    {
        TargetBox.ItemsSource = null;
        ResetDraft();
        try
        {
            var targets = FixtureDraftMode
                ? new[] { new DraftTarget("Fixture project / Sample policy",
                    new(fixtureProject.Id.ToString(), "fixture-policy", DevicePlatform.Windows),
                    [new("fixture-write-deny", "Block media")]) }
                : options.GetDraftTargets?.Invoke().ToArray() ?? [];
            TargetBox.ItemsSource = targets;
            DraftStatus.Text = targets.Length == 0 ? "No local draft targets are available." : "Select a project and policy.";
        }
        catch (Exception)
        {
            DraftStatus.Text = "Local draft targets could not be loaded.";
        }
    }

    private void ShowRules()
    {
        RuleBox.ItemsSource = (TargetBox.SelectedItem as DraftTarget)?.Rules.Select(rule => new RuleItem(rule)).ToArray();
        RuleBox.SelectedIndex = -1;
        ResetDraft();
    }

    private void ReviewDraft()
    {
        ResetDraft();
        if (result is not { } current || SelectedRow is not { } row ||
            TargetBox.SelectedItem is not DraftTarget target || RuleBox.SelectedItem is not RuleItem rule ||
            OperationBox.SelectedItem is not DeniedOperation denied)
            return;
        try
        {
            draft = DenyDraftPreview.Create(current, row.RowNumber, target.Target, rule.Rule, denied);
            var matches = draft.OtherObservedMatches;
            var remaining = matches.Count > 20 ? $"{Environment.NewLine}… {matches.Count - 20:N0} more rows" : "";
            var matchRows = string.Join(Environment.NewLine, matches.Take(20).Select(RowLabel));
            var vendorProduct = draft.Identifier.Product is { } product ? $" / {product}" : "";
            DraftReview.Text =
                $"Project {draft.Target.ProjectId} · Policy {draft.Target.PolicyId} · {draft.Target.Platform}{Environment.NewLine}" +
                $"Rule {draft.Rule.Id} ({draft.Rule.ObservedPolicyName}) · {draft.Operation}{Environment.NewLine}" +
                $"Selected row {row.RowNumber:N0} · Exact {draft.Identifier.Kind}: {draft.Identifier.Value}{vendorProduct}{Environment.NewLine}" +
                $"An exception using this identifier may also match devices outside the returned telemetry.{Environment.NewLine}" +
                $"{matches.Count:N0} other matching rows across the full result · {draft.RowsMissingComparableIdentifier:N0} rows lack comparable identifiers.{Environment.NewLine}" +
                HuntingCoverage.Qualification + Environment.NewLine + matchRows + remaining;
        }
        catch (InvalidOperationException error)
        {
            DraftStatus.Text = error.Message;
        }
        catch (ArgumentException)
        {
            DraftStatus.Text = "The selected target, rule or operation is invalid.";
        }
        UpdateActions();
    }

    private void ResetDraft()
    {
        draft = null;
        ConfirmBox.IsChecked = false;
        DraftReview.Text = "";
        DraftStatus.Text = "";
        UpdateActions();
    }

    private async Task SaveDraftAsync()
    {
        if (draft is not { } preview || ConfirmBox.IsChecked != true)
            return;
        await PerformAsync(DraftStatus, "The local draft could not be saved.", async token =>
        {
            var confirmed = preview.Confirm(true);
            if (options.SaveDraftAsync is { } save)
            {
                await save(confirmed, token);
                ResetDraft();
                DraftStatus.Text = "Local draft saved.";
            }
            else if (FixtureDraftMode)
            {
                fixtureDrafts.Add(confirmed);
                ResetDraft();
                DraftStatus.Text = $"Fixture draft kept for this editor session ({fixtureDrafts.Count:N0}).";
            }
        }, canCancel: false);
    }

    private async Task PreviewCandidateAsync()
    {
        if (PlatformBox.SelectedItem is not Platform platform || SelectedRow is not { } row)
            return;
        var mapping = MappingInput.FromHunting(platform == Platform.Windows ? DevicePlatform.Windows : DevicePlatform.MacOS, row);
        if (mapping.ToPeripheralCandidate() is not { } candidate)
        {
            CandidateStatus.Text = mapping.RequiresPlatformValidation
                ? "macOS hunting field mappings require live platform validation."
                : "The selected row lacks valid inventory candidate fields.";
            return;
        }

        var request = new CandidatePreviewRequest(platform,
            new(candidate.Name, candidate.VendorId, candidate.ProductId, candidate.SerialNumber),
            new(row.Source.Name, mapping.SourceRowNumber));
        await PerformAsync(CandidateStatus, "The inventory preview failed.", async token =>
        {
            CandidatePreviewResult preview;
            if (options.PreviewCandidatesAsync is { } callback)
                preview = await callback(request, token);
            else
            {
                var item = InventoryImport.Preview(fixtureProject, [request.Candidate]).Rows.Single();
                preview = new(item.Status, item.Issues);
            }

            token.ThrowIfCancellationRequested();
            var issues = string.Join(" ", preview.Issues.Select(issue => issue.Message));
            CandidateStatus.Text = $"{preview.Status} · {candidate.Name} · {candidate.VendorId}:{candidate.ProductId}" +
                (candidate.SerialNumber is { } serial ? $" · Serial {serial}" : "") +
                (FixtureMode && options.PreviewCandidatesAsync is null ? " · Fixture inventory" : "") +
                (issues.Length == 0 ? "" : $" · {issues}");
        });
    }

    private async Task PerformAsync(TextBlock status, string failure, Func<CancellationToken, Task> work, bool canCancel = true)
    {
        if (operation is not null)
            return;
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        UpdateActions(canCancel);
        try
        {
            await work(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            status.Text = "Canceled.";
        }
        catch (HuntingServiceException error)
        {
            status.Text = $"Hunting unavailable · HTTP {(int)error.Response.Status}.";
        }
        catch (GraphTransportException error)
        {
            status.Text = $"Graph read unavailable · {error.Failure}" +
                (error.Status is int code ? $" · HTTP {code}." : ".");
        }
        catch (Exception)
        {
            status.Text = failure;
        }
        finally
        {
            operation = null;
            UpdateActions();
        }
    }

    private void UpdateActions(bool canCancel = true)
    {
        var ready = operation is null;
        SourceBox.IsEnabled = DiscoveryButton.IsEnabled = ImpactButton.IsEnabled =
            QueryBox.IsEnabled = IntervalBox.IsEnabled = RunButton.IsEnabled = ready;
        CancelButton.IsEnabled = !ready && canCancel;
        ResultPanel.IsVisible = result is not null;
        FilterColumn.IsEnabled = FilterText.IsEnabled = RowsBox.IsEnabled = ready;
        CsvButton.IsEnabled = ready && result is not null && TopLevel.GetTopLevel(this)?.StorageProvider.CanSave == true;
        PreviousButton.IsEnabled = ready && page > 0;
        NextButton.IsEnabled = ready && (page + 1) * PageSize < filtered.Length;

        var draftAvailable = FixtureDraftMode || options.GetDraftTargets is not null && options.SaveDraftAsync is not null;
        TargetsButton.IsEnabled = TargetBox.IsEnabled = RuleBox.IsEnabled = OperationBox.IsEnabled = ready && draftAvailable;
        DraftPreviewButton.IsEnabled = ready && draftAvailable && SelectedRow is not null &&
            TargetBox.SelectedItem is DraftTarget && RuleBox.SelectedItem is RuleItem && OperationBox.SelectedItem is DeniedOperation;
        ConfirmBox.IsEnabled = ready && draft is not null;
        SaveDraftButton.IsEnabled = ConfirmBox.IsEnabled && ConfirmBox.IsChecked == true;
        PlatformBox.IsEnabled = ready && (FixtureMode || options.PreviewCandidatesAsync is not null);
        CandidateButton.IsEnabled = PlatformBox.IsEnabled && PlatformBox.SelectedItem is Platform && SelectedRow is not null;
    }

    private sealed record RowItem(HuntingRow Row, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record RuleItem(AffectedDenyRule Rule)
    {
        public override string ToString() => $"{Rule.ObservedPolicyName} ({Rule.Id})";
    }
}
