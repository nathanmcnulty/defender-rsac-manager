using System.Text.Json;
using Avalonia.Controls;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Graph;

internal sealed partial class FixtureApp
{
    private static async Task ExerciseLiveHuntingClient(Window owner)
    {
        var executable = typeof(FixtureApp).Assembly.Location;
        var helper = Path.Combine(AppContext.BaseDirectory, LiveHuntingTransport.HelperName);
        var graph = new PendingHuntingGraph();
        var editor = new HuntingEditor(new HuntingEditorOptions
        {
            CreateLiveClient = (tenant, path, script) =>
            {
                Require(path == executable && script == helper, "Live client received unexpected helper paths.");
                return new(new LiveHuntingTransport(tenant, graph));
            }
        });
        var window = new Window { Content = editor, Width = 1040, Height = 800 };
        window.Show(owner);
        try
        {
            T Find<T>(string name) where T : Control => editor.FindControl<T>(name)!;
            var tenant = Find<TextBox>("TenantBox");
            var run = Find<Button>("RunButton");
            var cancel = Find<Button>("CancelButton");
            var results = Find<Grid>("ResultPanel");
            var rows = Find<ListBox>("RowsBox");
            var status = Find<TextBlock>("QueryStatus");
            Find<ComboBox>("SourceBox").SelectedIndex = 1;
            Find<TextBox>("PowerShellBox").Text = executable;
            tenant.Text = FirstId;
            const string query = "DeviceEvents | take 1";
            Find<TextBox>("QueryBox").Text = query;
            Find<TextBox>("IntervalBox").Text = "P2D";
            var response = JsonSerializer.SerializeToElement(new
            {
                schema = new[] { new { name = "DeviceName", type = "String" } },
                results = new[] { new { DeviceName = "Synthetic" } }
            });

            async Task<CancellationToken> StartAsync()
            {
                graph = new PendingHuntingGraph();
                Click(window, "Run live query");
                var (request, token) = await graph.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Require(request == new GraphRequest(Guid.Parse(tenant.Text!), GraphOperation.RunHuntingQuery,
                    Query: query, Timespan: "P2D"), "Live Hunting changed the tenant, operation, KQL or interval.");
                Require(!run.IsEnabled && cancel.IsEnabled && !results.IsVisible && rows.ItemCount == 0,
                    "Running live Hunting retained rows or left the wrong actions enabled.");
                return token;
            }

            var canceled = await StartAsync();
            Click(window, "Cancel");
            Require(canceled.IsCancellationRequested, "Cancel did not reach the live transport.");
            graph.Response.SetResult(response);
            await WaitFor(() => run.IsEnabled);
            Require(status.Text == "Canceled." && !results.IsVisible, "A late result replaced cancellation.");

            var stale = await StartAsync();
            tenant.Text = SecondId;
            Require(stale.IsCancellationRequested, "Changing the tenant did not cancel the prior query.");
            graph.Response.SetResult(response);
            await WaitFor(() => run.IsEnabled);
            Require(string.IsNullOrEmpty(status.Text) && !results.IsVisible && rows.ItemCount == 0,
                "The previous tenant's query published stale feedback or rows.");

            await StartAsync();
            graph.Response.SetException(new GraphTransportException(GraphFailure.GraphRejected, 403));
            await WaitFor(() => run.IsEnabled);
            Require(status.Text?.Contains("HTTP 403") == true && !results.IsVisible && !cancel.IsEnabled,
                "Graph rejection lost its status or displayed results.");

            await StartAsync();
            graph.Response.SetResult(response);
            await WaitFor(() => run.IsEnabled);
            Require(results.IsVisible && rows.ItemCount == 1 && status.Text?.Contains(SecondId) == true,
                "Retry did not display the new tenant's live result.");
            Console.WriteLine("UI_FIXTURE_OK LiveHuntingClient");
        }
        finally
        {
            graph.Response.TrySetCanceled();
            window.Close();
        }
    }

    private sealed class PendingHuntingGraph : IGraphTransport
    {
        internal TaskCompletionSource<(GraphRequest, CancellationToken)> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<JsonElement> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<JsonElement> SendAsync(GraphRequest request, CancellationToken cancellationToken)
        {
            Started.SetResult((request, cancellationToken));
            // Deliberately complete after cancellation to exercise late delivery.
            return Response.Task;
        }
    }
}
