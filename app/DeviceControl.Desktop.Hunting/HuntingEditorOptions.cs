using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop.Hunting;

public sealed record DraftTarget(string Label, LocalPolicyTarget Target, IReadOnlyList<AffectedDenyRule> Rules)
{
    public override string ToString() => Label;
}

// Import preview can be shared with CSV or other callers. The reference is for display and traceability.
public sealed record CandidateEvidence(string Source, long RecordNumber);
public sealed record CandidatePreviewRequest(Platform Platform, PeripheralCandidate Candidate, CandidateEvidence Evidence);
public sealed record CandidatePreviewResult(ImportStatus Status, IReadOnlyList<ValidationIssue> Issues)
{
    public bool WasCanceled { get; init; }
}

public sealed class HuntingEditorOptions
{
    internal Func<Guid, string, string, GraphHuntingClient> CreateLiveClient { get; init; } =
        LiveHuntingTransport.CreateClient;
    public Func<string, Task<bool>>? ConfirmCsvOverwriteAsync { get; init; }
    public Func<IReadOnlyList<DraftTarget>>? GetDraftTargets { get; init; }
    public Func<LocalDenyDraft, CancellationToken, Task<bool>>? SaveDraftAsync { get; init; }
    public Action<LocalPolicyTarget>? OpenDraftTarget { get; init; }
    public Func<CandidatePreviewRequest, CancellationToken, Task<CandidatePreviewResult>>? PreviewCandidatesAsync { get; init; }
}
