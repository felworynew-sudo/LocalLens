namespace LocalLens;

// Corner work indicator lifecycle, driven from the main frame loop. It is only
// created in normal desktop mode (not --host / test fixtures) and stays out of
// screen capture (WDA_EXCLUDEFROMCAPTURE) and click-through.
internal sealed partial class Live
{
    StatusIndicator? indicator;
    bool indicatorScrolling;

    void InitializeIndicator()
    {
        if (indicator != null) return;
        try { indicator = new StatusIndicator(); }
        catch { indicator = null; }
    }

    void DisposeIndicator()
    {
        try { indicator?.Dispose(); } catch { }
        indicator = null;
    }

    void RefreshIndicator()
    {
        if (indicator == null) return;
        if (disposed || !tick.Enabled || closing)
        {
            indicator.SetState(IndicatorState.Hidden);
            return;
        }
        IndicatorState state;
        if (failure != null || languageIssue != null) state = IndicatorState.Error;
        else if (translating || transQueue.Count > 0) state = IndicatorState.Translating;
        else if (uiaState.Running || ocrState.Running || indicatorScrolling) state = IndicatorState.Scanning;
        else state = IndicatorState.Active;
        indicator.SetState(state);
    }
}
