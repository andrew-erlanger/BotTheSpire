namespace BotTheSpire.Driver;

public enum MapSuggestionTickAction
{
    /// <summary>The floor suggestion has already been rendered onto an open map.</summary>
    AlreadyRendered,

    /// <summary>A completed suggestion batch is retained and ready to render as soon as the map is open.</summary>
    RenderRetained,

    /// <summary>Async inference for this floor is currently in flight.</summary>
    AwaitInFlight,

    /// <summary>No request is in flight and nothing has been resolved or rendered for this floor yet.</summary>
    StartRequest,
}

/// <summary>
/// Pure-C# state machine separating map suggestion <b>requested</b>, <b>resolved</b>, and <b>rendered</b>
/// floor states so closing/reopening the map (or temporarily lacking a brain/active seat) never permanently
/// suppresses suggestions for the rest of a floor.
/// </summary>
public sealed class MapSuggestionStateTracker
{
    public static readonly (int Act, int Floor) None = (-1, -1);

    public (int Act, int Floor) RequestedFloor { get; private set; } = None;
    public (int Act, int Floor) ResolvedFloor { get; private set; } = None;
    public (int Act, int Floor) RenderedFloor { get; private set; } = None;

    public MapSuggestionTickAction Evaluate((int Act, int Floor) floorKey)
    {
        if (RenderedFloor == floorKey) return MapSuggestionTickAction.AlreadyRendered;
        if (ResolvedFloor == floorKey) return MapSuggestionTickAction.RenderRetained;
        if (RequestedFloor == floorKey) return MapSuggestionTickAction.AwaitInFlight;
        return MapSuggestionTickAction.StartRequest;
    }

    public void MarkRequested((int Act, int Floor) floorKey)
    {
        RequestedFloor = floorKey;
        if (ResolvedFloor == floorKey) ResolvedFloor = None;
    }

    public void MarkResolved((int Act, int Floor) floorKey)
    {
        if (RequestedFloor == floorKey) RequestedFloor = None;
        if (RenderedFloor != floorKey) ResolvedFloor = floorKey;
    }

    public void MarkRendered((int Act, int Floor) floorKey)
    {
        RenderedFloor = floorKey;
        if (RequestedFloor == floorKey) RequestedFloor = None;
        if (ResolvedFloor == floorKey) ResolvedFloor = None;
    }

    public void ClearPending(bool clearRendered = false)
    {
        RequestedFloor = None;
        ResolvedFloor = None;
        if (clearRendered) RenderedFloor = None;
    }

    public void ClearRequestedIf((int Act, int Floor) floorKey)
    {
        if (RequestedFloor == floorKey) RequestedFloor = None;
    }
}
