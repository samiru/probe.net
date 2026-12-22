using Microsoft.AspNetCore.Components;
using Probe.Sample.Blazor.Services;

namespace Probe.Sample.Blazor.Components.Pages;

public partial class EventHistory : ComponentBase
{
    [Inject]
    public EventHistoryClient Client { get; set; } = default!;

    [Parameter]
    public int CustomerId { get; set; } = 42;

    public int LoadCount { get; private set; }
    public int RenderRequestCount { get; private set; }
    public string LastPayload { get; private set; } = string.Empty;

    private bool _hasRenderHandle;

    protected override async Task OnInitializedAsync()
    {
        // Deliberate Blazor bottleneck 1: loads data in OnInitializedAsync AND again in OnParametersSetAsync
        LastPayload = await Client.FetchDashboardPayloadAsync(CustomerId).ConfigureAwait(false);
        LoadCount++;
    }

    protected override async Task OnParametersSetAsync()
    {
        // Deliberate Blazor bottleneck 2: re-fetches full data on every parameter set without change guard
        LastPayload = await Client.FetchDashboardPayloadAsync(CustomerId).ConfigureAwait(false);
        LoadCount++;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    public async Task RefreshBatchAsync()
    {
        // Deliberate Blazor bottleneck 3: excessive StateHasChanged calls inside loop
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(5).ConfigureAwait(false);
            RequestComponentStateHasChanged();
        }
    }

    private void RequestComponentStateHasChanged()
    {
        RenderRequestCount++;
        if (_hasRenderHandle)
        {
            StateHasChanged();
        }
    }

    /// <summary>
    /// Executes the realistic component lifecycle sequence for automated CLI/agent benchmarking
    /// without requiring a headless browser.
    /// </summary>
    public async Task<EventHistoryResult> ExecuteLifecycleScenarioAsync(EventHistoryClient client, int customerId, string mode)
    {
        Client = client;
        CustomerId = customerId;
        _hasRenderHandle = false;

        await OnInitializedAsync().ConfigureAwait(false);
        await OnParametersSetAsync().ConfigureAwait(false);
        // Simulate a parent re-render triggering OnParametersSetAsync a second time
        await OnParametersSetAsync().ConfigureAwait(false);
        await RefreshBatchAsync().ConfigureAwait(false);
        await OnAfterRenderAsync(firstRender: true).ConfigureAwait(false);

        return new EventHistoryResult(CustomerId, LoadCount, RenderRequestCount, mode, LastPayload.Length);
    }
}
