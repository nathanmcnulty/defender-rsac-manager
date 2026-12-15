using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DeviceControl.Graph;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop.Hunting;

public partial class HuntingEditor : UserControl
{
    private const int PageSize = 100;
    private readonly HuntingEditorOptions options;
    private readonly GraphHuntingClient fixtures;
    private CancellationTokenSource? operation;
    private bool operationCanCancel;
    private int queryRevision;
    private int projectRevision;
    private HuntingResult? result;
    private HuntingRow[] filtered = [];
    private DenyDraftPreview? draft;
    private LocalPolicyTarget? savedDraftTarget;
    private int page;

    private HuntingRow? SelectedRow => (RowsBox.SelectedItem as RowItem)?.Row;
    private bool IsLive => SourceBox.SelectedIndex == 1;

    public bool IsPublishingCsv { get; private set; }

    public HuntingEditor() : this(null) { }

    public HuntingEditor(HuntingEditorOptions? options) : this(options, null) { }

    public HuntingEditor(HuntingEditorOptions? options, GraphHuntingClient? fixtureClient)
    {
        this.options = options ?? new();
        fixtures = fixtureClient ?? HuntingQueries.Fixtures();
        InitializeComponent();
        SourceBox.SelectedIndex = 0;
        OperationBox.ItemsSource = Enum.GetValues<DeniedOperation>();
        PlatformBox.ItemsSource = Enum.GetValues<Platform>();

        SourceBox.SelectionChanged += (_, _) =>
        {
            FixtureHelp.IsVisible = !IsLive;
            LiveInputs.IsVisible = IsLive;
            QueryDetails.Header = IsLive ? "Query and connection settings" : "Preset query";
            QueryDetails.IsExpanded = IsLive;
            RunButton.Content = IsLive ? "Run live query" : "Run query";
            InvalidateQuery();
        };
        foreach (var input in new[] { QueryBox, IntervalBox, TenantBox, PowerShellBox })
            input.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.TextProperty)
                    InvalidateQuery();
            };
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
        GoToDraftButton.Click += (_, _) =>
        {
            if (TargetBox.ItemCount == 0)
                LoadTargets();
            var next = TargetBox.IsEnabled ? (Control)TargetBox : TargetsButton;
            next.BringIntoView();
            next.Focus(NavigationMethod.Tab);
        };
        TargetBox.SelectionChanged += (_, _) => ShowRules();
        RuleBox.SelectionChanged += (_, _) => ResetDraft();
        OperationBox.SelectionChanged += (_, _) => ResetDraft();
        ConfirmBox.IsCheckedChanged += (_, _) => UpdateActions();
        DraftPreviewButton.Click += (_, _) =>
        {
            ReviewDraft();
            if (draft is not null)
                Dispatcher.UIThread.Post(() =>
                {
                    if (draft is not null)
                    {
                        DraftReview.Focus(NavigationMethod.Tab);
                        SaveDraftButton.BringIntoView();
                    }
                }, DispatcherPriority.Loaded);
        };
        SaveDraftButton.Click += async (_, _) => await SaveDraftAsync();
        OpenDraftTargetButton.Click += (_, _) =>
        {
            if (savedDraftTarget is { } target)
                this.options.OpenDraftTarget?.Invoke(target);
        };
        PlatformBox.SelectionChanged += (_, _) =>
        {
            CandidateStatus.Text = "";
            UpdateActions();
        };
        CandidateButton.Click += async (_, _) => await PreviewCandidateAsync();
        DetachedFromVisualTree += (_, _) => operation?.Cancel();

        SetPreset(HuntingPresets.Discovery);
    }

    public bool FocusResultsFilter() =>
        ResultPanel.IsEffectivelyVisible && FilterText.Focus(NavigationMethod.Tab);

    public void ResetProjectContext()
    {
        projectRevision++;
        operation?.Cancel();
        TargetBox.ItemsSource = null;
        CandidateStatus.Text = "";
        ResetDraft();
    }

    private void SetPreset(HuntingQuery preset)
    {
        QueryBox.Text = preset.Query;
        IntervalBox.Text = preset.Timespan;
        InvalidateQuery();
    }

    private void ClearResult()
    {
        result = null;
        filtered = [];
        page = 0;
        PageText.Text = "";
        FilterColumn.ItemsSource = null;
        FilterText.Text = "";
        RowsBox.SelectedIndex = -1;
        RowsBox.ItemsSource = null;
        RowDetails.Text = "";
        ResultContext.Text = "";
        CoverageText.Text = "";
        ExportStatus.Text = "";
        TargetBox.ItemsSource = null;
        OperationBox.SelectedIndex = -1;
        PlatformBox.SelectedIndex = -1;
        CandidateStatus.Text = "";
        ResetDraft();
        UpdateActions();
    }

    private void InvalidateQuery()
    {
        queryRevision++;
        if (operationCanCancel)
            operation?.Cancel();
        QueryStatus.Text = "";
        ClearResult();
    }

    private async Task RunQueryAsync()
    {
        if (operation is not null)
            return;

        var revision = queryRevision;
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

        var live = IsLive;
        GraphHuntingClient client;
        if (live)
        {
            if (!Guid.TryParseExact(TenantBox.Text?.Trim(), "D", out var tenant) || tenant == Guid.Empty)
            {
                QueryStatus.Text = "Enter a non-empty tenant GUID in hyphenated format.";
                return;
            }

            var executable = PowerShellBox.Text?.Trim() ?? "";
            if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            {
                QueryStatus.Text = "PowerShell 7 was not found. Enter the absolute path to a trusted pwsh executable.";
                return;
            }

            var helper = Path.Combine(AppContext.BaseDirectory, LiveHuntingTransport.HelperName);
            if (!File.Exists(helper))
            {
                QueryStatus.Text = "The shipped Invoke-DeviceControlGraph.ps1 helper is missing from the app directory.";
                return;
            }

            client = options.CreateLiveClient(tenant, executable, helper);
        }
        else
        {
            if (query != HuntingPresets.Discovery && query != HuntingPresets.PolicyImpact)
            {
                QueryStatus.Text = "To use offline sample data, reload the Discovery or Policy impact preset.";
                return;
            }

            client = fixtures;
        }

        QueryStatus.Text = live ? "Running live query…" : "Loading sample data…";
        await PerformAsync(QueryStatus, live ? "The live hunting request failed." : "The sample data could not be loaded.", async token =>
        {
            var response = await Task.Run(() => client.RunAsync(query, token), token);
            token.ThrowIfCancellationRequested();
            if (revision != queryRevision)
                return;
            result = response;
            var requestId = response.Source.RequestId is { Length: > 0 } id ? $" · Request {id}" : "";
            var source = live ? "Live Microsoft Graph" : "Offline sample data";
            var interval = response.Source.Query.Timespan switch
            {
                "P7D" => "Last 7 days (P7D)",
                null => "Omitted",
                var value => value
            };
            ResultContext.Text = $"{source} · Query interval: {interval}";
            var name = live ? response.Source.Name :
                query == HuntingPresets.Discovery ? "Discovery" : "Policy impact";
            QueryStatus.Text = $"{name} · {response.Coverage.ReturnedRows:N0} returned{requestId}";
            var limit = response.Coverage.ReachedRowLimit ? "The service row limit was reached. " : "";
            CoverageText.Text = $"{limit}{HuntingCoverage.Qualification}";
            FilterColumn.ItemsSource = response.Schema.Select(column => column.Name).ToArray();
            FilterColumn.SelectedIndex = response.Schema.Count > 0 ? 0 : -1;
            FilterText.Text = "";
            ApplyFilter();
        });
        if (revision != queryRevision || result is null)
            return;

        // Let the result panel lay out before bringing the rows into view.
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != queryRevision || !ResultPanel.IsEffectivelyVisible)
                return;
            (filtered.Length == 0 ? (Control)PageText : RowsBox).BringIntoView();
        }, DispatcherPriority.Background);
    }

    private static string LiveFailure(GraphTransportException error) => error.Failure switch
    {
        GraphFailure.Unavailable => "The live helper could not start or load a compatible Microsoft.Graph.Authentication module (2.37.0 or later).",
        GraphFailure.AuthenticationFailed => "Live sign-in failed. Check browser access, tenant selection, consent and tenant sign-in policy.",
        GraphFailure.GraphRejected => $"Microsoft Graph rejected the live query (HTTP {error.Status}). Check query syntax, consent and hunting access.",
        GraphFailure.ResponseTooLarge => "The live response exceeded the helper size limit. Narrow the query or interval and run it again.",
        GraphFailure.InvalidRequest => "The live helper rejected the request.",
        GraphFailure.ProtocolError => "The live helper could not return a valid response. Check the PowerShell 7 executable and shipped helper.",
        _ => "The live hunting request failed."
    };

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

        var revision = queryRevision;
        await PerformAsync(ExportStatus, "CSV export failed.", async token =>
        {
            using var file = await storage.SaveFilePickerAsync(new()
            {
                Title = "Export filtered hunting rows",
                SuggestedFileName = "hunting-results.csv",
                DefaultExtension = "csv",
                ShowOverwritePrompt = false,
                FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
            });
            if (revision != queryRevision)
                return;
            if (file is null)
            {
                ExportStatus.Text = "CSV export canceled.";
                return;
            }

            if (file.TryGetLocalPath() is not { } path)
            {
                ExportStatus.Text = "Choose a local folder that supports safe CSV publication.";
                return;
            }

            try
            {
                using var destination = new HuntingCsvDestination(path);
                if (destination.Exists &&
                    (options.ConfirmCsvOverwriteAsync is not { } confirm || !await confirm(path)))
                {
                    if (revision == queryRevision)
                        ExportStatus.Text = "CSV export canceled.";
                    return;
                }
                if (revision != queryRevision)
                    return;

                var backup = await PublishCsvAsync(destination, writer => current.WriteCsv(writer, filters), token);
                if (revision == queryRevision)
                    ExportStatus.Text = backup is null
                        ? "Filtered rows exported."
                        : $"Filtered rows exported. Previous file was moved to '{backup}'.";
            }
            catch (IOException error) when (revision == queryRevision)
            {
                ExportStatus.Text = error.Message;
                return;
            }
        }, canCancel: false);
    }

    internal async Task<string?> PublishCsvAsync(HuntingCsvDestination destination, Action<TextWriter> serialize,
        CancellationToken token, Action<string, string>? publish = null)
    {
        // Navigation can request cancellation, but the worker must finish publication or recovery once backup begins.
        IsPublishingCsv = true;
        try
        {
            return await Task.Run(() => destination.Publish(serialize, token, publish: publish), token);
        }
        finally
        {
            IsPublishingCsv = false;
        }
    }

    private void LoadTargets()
    {
        TargetBox.ItemsSource = null;
        ResetDraft();
        try
        {
            var targets = options.GetDraftTargets?.Invoke().ToArray() ?? [];
            TargetBox.ItemsSource = targets;
            DraftStatus.Text = targets.Length == 0
                ? "No draft targets found. Open a project, select Windows, and import a policy with a named deny rule."
                : "";
        }
        catch (Exception)
        {
            DraftStatus.Text = "Local draft targets could not be loaded.";
        }
        UpdateActions();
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
            var media = draft.MediaReview;
            var proposalEvidence = media.Status switch
            {
                UsbStorReviewStatus.Corroborated =>
                    $"USBSTOR evidence · Serial {media.Media.SerialNumber} · VID/PID {media.Media.VendorId}/{media.Media.ProductId}." +
                    $" {media.RepeatedObservations} repeat, {media.SameModelObservations} same-model distinct-identity," +
                    $" {media.IncompleteObservations} incomplete observations.",
                UsbStorReviewStatus.ConflictingObservations =>
                    $"{media.ConflictingObservations} observations conflict with this device identity. Investigate before proposing an exception.",
                UsbStorReviewStatus.SerialDisagreement =>
                    "The serial field disagrees with the instance path. Collect corroborating evidence for an exception proposal.",
                UsbStorReviewStatus.UnsupportedPath =>
                    "This path is outside the supported serial-backed USBSTOR form for an exception proposal.",
                _ => "An exception proposal requires a full USBSTOR path, serial, VID/PID, and endpoint ID from the same row."
            };
            DraftReview.Text =
                $"Policy {target.Label} · {draft.Target.Platform}{Environment.NewLine}" +
                $"Rule {draft.Rule.ObservedPolicyName} · {draft.Operation}{Environment.NewLine}" +
                $"Project ID {draft.Target.ProjectId} · Policy ID {draft.Target.PolicyId} · Rule ID {draft.Rule.Id}{Environment.NewLine}" +
                $"Selected row {row.RowNumber:N0} · Exact {draft.Identifier.Kind}: {draft.Identifier.Value}{vendorProduct}{Environment.NewLine}" +
                proposalEvidence + Environment.NewLine +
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
        savedDraftTarget = null;
        ConfirmBox.IsChecked = false;
        DraftReview.Text = "";
        DraftStatus.Text = "";
        UpdateActions();
    }

    private async Task SaveDraftAsync()
    {
        if (draft is not { } preview || ConfirmBox.IsChecked != true || options.SaveDraftAsync is not { } save)
            return;
        var revision = queryRevision;
        await PerformAsync(DraftStatus, "The local draft could not be saved.", async token =>
        {
            var added = await save(preview.Confirm(true), token);
            token.ThrowIfCancellationRequested();
            if (revision != queryRevision)
                return;
            ResetDraft();
            var outcome = added
                ? "Draft added. Save the project to keep it. Saving requires project format 3, which older apps cannot open."
                : "This draft is already in the project.";
            savedDraftTarget = preview.Target;
            DraftStatus.Text = $"{outcome} The review records evidence. Policy files are unchanged.";
        }, canCancel: false, usesProjectContext: true);
    }

    private async Task PreviewCandidateAsync()
    {
        if (PlatformBox.SelectedItem is not Platform platform || SelectedRow is not { } row ||
            options.PreviewCandidatesAsync is not { } callback)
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
            var preview = await callback(request, token);
            token.ThrowIfCancellationRequested();
            if (preview.WasCanceled)
            {
                CandidateStatus.Text = "Candidate review canceled.";
                return;
            }
            var issues = string.Join(" ", preview.Issues.Select(issue => issue.Message));
            CandidateStatus.Text = $"{preview.Status} · {candidate.Name} · {candidate.VendorId}:{candidate.ProductId}" +
                (candidate.SerialNumber is { } serial ? $" · Serial {serial}" : "") +
                (issues.Length == 0 ? "" : $" · {issues}");
        }, usesProjectContext: true);
    }

    private async Task PerformAsync(TextBlock status, string failure, Func<CancellationToken, Task> work,
        bool canCancel = true, bool usesProjectContext = false)
    {
        if (operation is not null)
            return;
        using var cancellation = new CancellationTokenSource();
        var revision = queryRevision;
        var context = projectRevision;
        operation = cancellation;
        operationCanCancel = canCancel;
        UpdateActions();
        try
        {
            await work(cancellation.Token);
        }
        catch (Exception) when (revision != queryRevision || (usesProjectContext && context != projectRevision))
        {
            // Feedback belongs to the query and workspace that started the operation.
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            status.Text = "Canceled.";
        }
        catch (HuntingServiceException error)
        {
            status.Text = $"Hunting unavailable · HTTP {(int)error.Response.Status}.";
        }
        catch (GraphTransportException error) when (status == QueryStatus)
        {
            status.Text = cancellation.IsCancellationRequested ? "Canceled." : LiveFailure(error);
        }
        catch (InvalidOperationException error) when (status != QueryStatus)
        {
            status.Text = error.Message;
        }
        catch (Exception)
        {
            status.Text = failure;
        }
        finally
        {
            operation = null;
            operationCanCancel = false;
            UpdateActions();
        }
    }

    private void UpdateActions()
    {
        var ready = operation is null;
        SourceBox.IsEnabled = TenantBox.IsEnabled = PowerShellBox.IsEnabled = ready;
        DiscoveryButton.IsEnabled = ImpactButton.IsEnabled =
            QueryBox.IsEnabled = IntervalBox.IsEnabled = RunButton.IsEnabled = ready;
        CancelButton.IsVisible = CancelButton.IsEnabled = !ready && operationCanCancel;
        ResultPanel.IsVisible = result is not null;
        FilterColumn.IsEnabled = FilterText.IsEnabled = RowsBox.IsEnabled = ready;
        CsvButton.IsEnabled = ready && result is not null && TopLevel.GetTopLevel(this)?.StorageProvider.CanSave == true;
        PreviousButton.IsEnabled = ready && page > 0;
        NextButton.IsEnabled = ready && (page + 1) * PageSize < filtered.Length;

        var draftAvailable = options.GetDraftTargets is not null && options.SaveDraftAsync is not null;
        GoToDraftButton.IsVisible = draftAvailable &&
            string.Equals(SelectedRow?.Value("RemovableStoragePolicyVerdict")?.Trim(), "Deny", StringComparison.OrdinalIgnoreCase);
        GoToDraftButton.IsEnabled = ready;
        RowDetails.IsVisible = SelectedRow is not null;
        TargetsButton.IsEnabled = ready && draftAvailable;
        TargetBox.IsEnabled = TargetsButton.IsEnabled && TargetBox.ItemCount > 0;
        RuleBox.IsEnabled = TargetsButton.IsEnabled && RuleBox.ItemCount > 0;
        OperationBox.IsEnabled = TargetsButton.IsEnabled && SelectedRow is not null;
        DraftPreviewButton.IsEnabled = ready && draftAvailable && SelectedRow is not null &&
            TargetBox.SelectedItem is DraftTarget && RuleBox.SelectedItem is RuleItem && OperationBox.SelectedItem is DeniedOperation;
        DraftHint.Text = DraftInstruction(draftAvailable);
        DraftReview.IsVisible = draft is not null;
        ConfirmBox.IsEnabled = ready && draft is not null;
        SaveDraftButton.IsEnabled = ConfirmBox.IsEnabled && ConfirmBox.IsChecked == true;
        OpenDraftTargetButton.IsVisible = savedDraftTarget is not null && options.OpenDraftTarget is not null;
        OpenDraftTargetButton.IsEnabled = ready && OpenDraftTargetButton.IsVisible;
        PlatformBox.IsEnabled = ready && options.PreviewCandidatesAsync is not null;
        CandidateButton.IsEnabled = PlatformBox.IsEnabled && PlatformBox.SelectedItem is Platform && SelectedRow is not null;
    }

    private string DraftInstruction(bool available)
    {
        if (!available)
            return "Open a local project to prepare a draft.";
        if (SelectedRow is null)
            return "Select a denied result above to start.";
        if (TargetBox.ItemCount == 0)
            return "Load project policies to see available draft targets.";
        if (TargetBox.SelectedItem is null)
            return "Choose the policy for this draft.";
        if (RuleBox.SelectedItem is null || OperationBox.SelectedItem is null)
            return "Choose the affected deny rule and operation.";
        return draft is null
            ? "Review the identifier and other matching rows."
            : "Check the review box, then select Save local draft. The draft stays in this project.";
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
