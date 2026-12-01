using System.Net;
using System.Text.Json;
using DeviceControl.Graph;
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
public sealed record CandidatePreviewResult(ImportStatus Status, IReadOnlyList<ValidationIssue> Issues);

public sealed class HuntingEditorOptions
{
    public IHuntingTransport? ReadTransport { get; init; }
    public Func<IReadOnlyList<DraftTarget>>? GetDraftTargets { get; init; }
    public Func<LocalDenyDraft, CancellationToken, Task>? SaveDraftAsync { get; init; }
    public Func<CandidatePreviewRequest, CancellationToken, Task<CandidatePreviewResult>>? PreviewCandidatesAsync { get; init; }
}

/// <summary>Adapts the opt-in Graph fallback to the hunting client's read endpoint.</summary>
public sealed class GraphFallbackHuntingTransport : IHuntingTransport
{
    private readonly IGraphTransport graph;
    private readonly Guid tenantId;

    public GraphFallbackHuntingTransport(IGraphTransport graph, Guid tenantId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Select a tenant for Graph reads.", nameof(tenantId));
        this.graph = graph;
        this.tenantId = tenantId;
    }

    public async Task<HuntingResponse> SendAsync(HuntingRequest request, CancellationToken cancellationToken)
    {
        if (request.Method != "POST" || request.Path != GraphHuntingClient.Path)
            throw new ArgumentException("Only the hunting read endpoint is supported.", nameof(request));

        var query = JsonSerializer.Deserialize<HuntingQuery>(request.Body);
        ArgumentException.ThrowIfNullOrWhiteSpace(query?.Query);
        var result = await graph.SendAsync(new(tenantId, GraphOperation.RunHuntingQuery,
            Query: query.Query, Timespan: query.Timespan), cancellationToken).ConfigureAwait(false);
        return new(HttpStatusCode.OK, result.GetRawText(), "Graph fallback");
    }
}
