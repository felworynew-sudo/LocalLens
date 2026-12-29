using System.Drawing;
using System.Drawing.Drawing2D;

namespace LocalLens;

// Pointer-driven input: page-scroll following and Alt+drag selection/copy of
// translated labels. Kept in a partial file so the main frame loop stays focused.
internal sealed partial class Live
{
    readonly ScrollProbe scrollProbe = new();
    PointerHook? pointerHook;
    long wheelDeltaAccum;
    long wheelLastAt = long.MinValue / 4;
    long scrollActiveUntil;
    double scrollSensitivity = 56.0; // pixels per 120-unit wheel notch, adapted to the current page
    int scrollFrames;
    long lastScrollDiagAt;

    readonly List<SelectionLine> selectionLines = new();
    SelectionResult selectionResult = SelectionResult.Empty;
    bool selectionDragging;
    bool selectionMoved;
    int selectionAnchorLine, selectionAnchorChar;
    long selectionKeepUntil;
    Point hookMovedTo;
    bool hookMovedValid;
    QuickController? quick;

    void InitializePointer()
    {
        try
        {
            pointerHook = new PointerHook
            {
                Wheel = OnPointerWheel,
                LeftDown = OnPointerLeftDown,
                MouseMove = OnPointerMouseMove,
                LeftUp = OnPointerLeftUp,
                RightDown = OnPointerRightDown,
                RightUp = OnPointerRightUp
            };
        }
        catch { pointerHook = null; }
    }

    void InitializeQuick()
    {
        if (quick != null) return;
        Diag.Event("pointer_hook", ("installed", pointerHook?.Installed ?? false));
        quick = new QuickController(
            Post,
            () => !disposed && tick.Enabled && !closing,
            () => targetSetting,
            OpenPanel,
            () => { try { layer.Dismiss(); } catch { } },
            layer.Surface);
    }

    bool OnPointerRightDown(Point screen) => quick?.OnRightDown(screen) ?? false;
    bool OnPointerRightUp(Point screen) => quick?.OnRightUp(screen) ?? false;

    void DisposePointer()
    {
        try { quick?.Dispose(); } catch { }
        quick = null;
        try { pointerHook?.Dispose(); } catch { }
        pointerHook = null;
    }

    void ResetScrollAndSelection()
    {
        scrollProbe.Reset();
        wheelDeltaAccum = 0;
        wheelLastAt = long.MinValue / 4;
        scrollActiveUntil = 0;
        scrollSensitivity = 56.0;
        scrollFrames = 0;
        hookMovedValid = false;
        selectionLines.Clear();
        selectionResult = SelectionResult.Empty;
        selectionDragging = false;
        selectionMoved = false;
        selectionKeepUntil = 0;
        quick?.OnAppReset();
    }

    bool OnPointerWheel(Point screen, int delta)
    {
        if (disposed || target == IntPtr.Zero || area.IsEmpty || !area.Contains(screen))
            return false;
        if (quick?.IsOwnPoint(screen) == true) return false;
        long now = clock.ElapsedMilliseconds;
        // A real wheel event can interrupt the quiet interval for an
        // animated game. Preserve the normal scroll cadence within a burst.
        if (gameSurface && now - wheelLastAt >= 480) NoteFrameChange();
        wheelDeltaAccum += delta;
        wheelLastAt = now;
        scrollActiveUntil = Math.Max(scrollActiveUntil, now + 150);
        RequestTick();
        return false;
    }

    List<SelectionLine> BuildSelectionLines()
    {
        var items = new List<(int Top, int Left, SelectionLine Line)>();
        foreach (var e in active)
        {
            if (e.Hidden || !e.Painted) continue;
            string? tr = e.Translation ?? e.Preview;
            if (string.IsNullOrEmpty(tr)) continue;
            if (tr.Equals(e.Source.Text, StringComparison.OrdinalIgnoreCase)) continue;
            var box = e.Source.Box;
            box.Offset(0, e.Offset);
            if (box.Width < 8 || box.Height < 5) continue;
            items.Add((box.Top, box.Left, new SelectionLine(box, tr)));
        }
        items.Sort((a, b) => a.Top != b.Top ? a.Top.CompareTo(b.Top) : a.Left.CompareTo(b.Left));
        var lines = new List<SelectionLine>(items.Count);
        foreach (var item in items) lines.Add(item.Line);
        return lines;
    }

    bool OnPointerLeftDown(Point screen)
    {
        if (disposed || target == IntPtr.Zero || area.IsEmpty) return false;
        bool own = quick?.IsOwnPoint(screen) ?? false;
        quick?.OnLeftDown(screen, own);
        if (own) return false;
        if (!PointerHook.AltDown || !area.Contains(screen)||!Layer.IsWindowVisible(layer.Surface)||
            target!=Layer.GetForegroundWindow())
            return false;
        var lines = BuildSelectionLines();
        if (lines.Count == 0) return false;
        var local = new Point(screen.X - area.X, screen.Y - area.Y);
        var hit = TextSelection.Hit(lines, local, clamp: false);
        if (hit is not (int line, int ch)) return false;
        quick?.CancelLeftGesture();
        selectionLines.Clear();
        selectionLines.AddRange(lines);
        selectionDragging = true;
        selectionMoved = false;
        selectionAnchorLine = line;
        selectionAnchorChar = ch;
        selectionResult = SelectionResult.Empty;
        selectionKeepUntil = 0;
        UpdateSelection(screen);
        visibleDirty = true;
        return true;
    }

    bool OnPointerMouseMove(Point screen)
    {
        if (disposed) return false;
        if (selectionDragging)
        {
            UpdateSelection(screen);
            visibleDirty = true;
            return true;
        }
        if (quick?.IsOwnPoint(screen) != true) quick?.OnMove(screen);
        // Dragging/moving the window itself: follow the live window origin with
        // the layer immediately, using the pointer stream instead of waiting for
        // the next capture/track pass. Entry offsets are window-relative.
        if (PointerHook.LeftButtonDown && target != IntPtr.Zero && !area.IsEmpty && Layer.GetForegroundWindow()==target &&
            Layer.IsWindowVisible(layer.Surface))
        {
            var current = Layer.Area(target);
            if (!current.IsEmpty && current.Size==area.Size &&
                (!hookMovedValid ? current.Location!=area.Location : current.Location!=hookMovedTo))
            {
                try
                {
                    layer.MoveOnly(current.Location);
                    hookMovedTo = current.Location;
                    hookMovedValid = true;
                }
                catch { }
            }
        }
        return false;
    }

    bool OnPointerLeftUp(Point screen)
    {
        if (!selectionDragging)
        {
            quick?.OnLeftUp(screen);
            return false;
        }
        string text = "";
        if (!disposed)
        {
            UpdateSelection(screen);
            text = selectionResult.Text;
            selectionDragging = false;
            selectionKeepUntil = text.Length > 0 ? clock.ElapsedMilliseconds + 1600 : 0;
            visibleDirty = true;
            string copy = text;
            if (copy.Length > 0) Post(() => CopySelection(copy));
        }
        else selectionDragging = false;
        return true;
    }

    void UpdateSelection(Point screen)
    {
        if (selectionLines.Count == 0 || area.IsEmpty) return;
        var local = new Point(screen.X - area.X, screen.Y - area.Y);
        var hit = TextSelection.Hit(selectionLines, local, clamp: true);
        if (hit is not (int line, int ch)) return;
        if (line != selectionAnchorLine || ch != selectionAnchorChar) selectionMoved = true;
        if (!selectionMoved)
        {
            var (a, b) = TextSelection.WordAt(selectionLines[selectionAnchorLine], selectionAnchorChar);
            selectionResult = TextSelection.Build(selectionLines, selectionAnchorLine, a, selectionAnchorLine, b);
        }
        else
        {
            selectionResult = TextSelection.Build(selectionLines, selectionAnchorLine, selectionAnchorChar, line, ch);
        }
    }

    void CopySelection(string text)
    {
        if (disposed || text.Length == 0) return;
        try
        {
            Clipboard.SetDataObject(text, true);
            Diag.Event("select_copy", ("len", text.Length));
        }
        catch (Exception first)
        {
            try
            {
                Clipboard.SetText(text);
                Diag.Event("select_copy", ("len", text.Length), ("fallback", true));
            }
            catch (Exception second)
            {
                Diag.Event("select_copy", ("ok", false), ("err", second.GetBaseException().Message));
                Status("Буфер обмена · " + first.GetBaseException().Message);
            }
        }
    }

    void ExpireSelection(long now)
    {
        if (!selectionDragging && selectionResult.Rects.Count > 0 && now >= selectionKeepUntil)
        {
            selectionResult = SelectionResult.Empty;
            visibleDirty = true;
        }
    }

    void DrawSelection(Graphics g)
    {
        if (selectionResult.Rects.Count == 0) return;
        var state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(Color.FromArgb(96, Brand.Acid));
            foreach (var rect in selectionResult.Rects)
            {
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                using var path = UiDraw.Capsule(rect);
                g.FillPath(brush, path);
            }
        }
        finally { g.Restore(state); }
    }

    void ShiftSelectionHighlight(int dy)
    {
        if (dy == 0 || selectionDragging || selectionResult.Rects.Count == 0) return;
        if (selectionResult.Rects is List<Rectangle> rects)
            for (int i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                r.Offset(0, dy);
                rects[i] = r;
            }
    }

    // Shift all labels with the measured page motion. Each label first verifies
    // the predicted global shift, then the unchanged (pinned) position, and only
    // falls back to the full probe tracker for labels that disagree with both.
    void ApplyScrollShift(Frame f, int dy, long now)
    {
        if (dy == 0) return;
        ShiftSelectionHighlight(dy);
        for (int i = active.Count - 1; i >= 0; i--)
        {
            var entry = active[i];
            bool known = KnownPlate(entry, out ulong stamp);
            Point? next;
            if (PinnedInk(entry,f))next=entry.Delta;
            else if (known)
            {
                next = TrackPlate(entry, f, stamp, new Point(0, dy), out bool skipped);
                // The global shift was measured from the current pixels.
                // TrackPlate already searched stationary and moved matches.
                if (next is null && !skipped && !ExitsVertical(entry.Original.Box,entry.Delta,dy,f.H))
                    next = Motion.Track(entry.Original, f, entry.Delta, new Point(0, dy));
            }
            else
            {
                next = Motion.Follow(entry.Original, f, entry.Delta, 0, dy);
                if (next is null && !CheapFragment(entry,now))
                    next = Motion.Track(entry.Original, f, entry.Delta, new Point(0, dy));
            }
            if (next is not Point shift)
            {
                QueueSign(entry,f);
                active.RemoveAt(i);
                entry.Hidden = true;
                entry.LostAt = now;
                entry.Misses = 0;
                entry.MissedScroll = 0;
                lost.Add(entry);
                visibleDirty = true;
                Diag.Event("hidden", ("id", entry.Id));
                continue;
            }
            if (shift != entry.Delta)
            {
                Point step = new(shift.X - entry.Delta.X, shift.Y - entry.Delta.Y);
                entry.Velocity = new Point(Math.Clamp(step.X, -600, 600), Math.Clamp(step.Y, -600, 600));
                entry.LastVerifiedStep = entry.Velocity;
                if (known) RememberPlateStep(entry, step);
                if (shift.X != entry.Delta.X) entry.Source = Motion.ShiftX(entry.Original, shift.X);
                entry.Delta = shift;
                entry.Offset = shift.Y;
                entry.LastMovedAt = now;
                visibleDirty = true;
            }
            else entry.Velocity = Point.Empty;
            AdvanceEntryState(entry, now);
        }
        for (int i = lost.Count - 1; i >= 0; i--){
            var e=lost[i];
            if(now-e.LostAt>=TrackGraceMs){lost.RemoveAt(i);continue;}
            if(CheckReturningRow(e,f,dy,now) is not Point found)continue;
            lost.RemoveAt(i);
            e.Hidden=false;e.Misses=e.MissedScroll=0;
            e.Velocity=found==e.Delta?Point.Empty:new Point(0,dy);
            e.Delta=found;e.Offset=found.Y;e.LastMovedAt=now;
            active.Add(e);visibleDirty=true;
            AdvanceEntryState(e,now);
            Diag.Event("recover",("id",e.Id));
        }
        scrollFrames++;
        if (Diag.FramesEnabled && now - lastScrollDiagAt >= 120)
        {
            Diag.Event("scroll_follow", ("dy", dy), ("frames", scrollFrames), ("sens", Math.Round(scrollSensitivity, 1)));
            scrollFrames = 0;
            lastScrollDiagAt = now;
        }
    }
}
