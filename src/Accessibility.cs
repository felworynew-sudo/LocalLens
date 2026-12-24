using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace LocalLens;

internal static class Accessibility
{
    // Reads visible buttons, links, menu items, tabs and text labels from the
    // window's automation tree. Rectangles are relative to screenArea's origin;
    // partially visible elements are ignored.
    public static List<(string Text, System.Drawing.Rectangle Box)> Read(
        IntPtr hwnd, System.Drawing.Rectangle screenArea)
        => Read(hwnd,screenArea,out _);

    public static List<(string Text, System.Drawing.Rectangle Box)> Read(
        IntPtr hwnd, System.Drawing.Rectangle screenArea,
        out Dictionary<System.Drawing.Rectangle,string> fonts)
    {
        fonts = new();
        var results = new List<(string, System.Drawing.Rectangle)>();
        if (hwnd == IntPtr.Zero || screenArea.IsEmpty)
            return results;

        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null)
                return results;

            var condition = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));

            // Cache only the properties inspected on each returned element.
            var request = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                // A live reference is needed only for a text range. All normal
                // element reads, including pattern availability, stay cached.
                AutomationElementMode = AutomationElementMode.Full
            };
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.BoundingRectangleProperty);
            request.Add(AutomationElement.IsOffscreenProperty);
            request.Add(AutomationElement.IsPasswordProperty);
            request.Add(AutomationElement.NativeWindowHandleProperty);
            request.Add(AutomationElement.IsTextPatternAvailableProperty);
            var hints = new FontHints(hwnd);

            const int maxResults = 500;

            using (request.Activate())
            {
                AutomationElementCollection found;
                try { found = root.FindAll(TreeScope.Descendants, condition); }
                catch (COMException) { return results; }
                catch (ElementNotAvailableException) { return results; }
                catch (InvalidOperationException) { return results; }

                foreach (AutomationElement node in found)
                {
                    if (results.Count >= maxResults)
                        break;

                    try
                    {
                        if (node.Cached.IsOffscreen || node.Cached.IsPassword)
                            continue; // edit/password fields are never reported

                        var type = node.Cached.ControlType;
                        if (type == ControlType.Edit)
                            continue;

                        string? text = node.Cached.Name?.Trim();
                        if (string.IsNullOrEmpty(text))
                            continue;

                        System.Windows.Rect raw = node.Cached.BoundingRectangle;
                        if (raw.IsEmpty || raw.Width <= 0 || raw.Height <= 0)
                            continue;

                        var box = new System.Drawing.Rectangle(
                            (int)raw.Left, (int)raw.Top, (int)raw.Width, (int)raw.Height);

                        // Skip partially visible labels rather than clipping them.
                        if (box.Left < screenArea.Left || box.Top < screenArea.Top ||
                            box.Right > screenArea.Right || box.Bottom > screenArea.Bottom)
                            continue;

                        var nativeHandle = new IntPtr(node.Cached.NativeWindowHandle);
                        if (!IsNativeChildInsideVisibleAncestors(hwnd, nativeHandle, box))
                            continue;

                        box.X -= screenArea.X;
                        box.Y -= screenArea.Y;
                        results.Add((text, box));
                        if (hints.Read(node, nativeHandle, box, text) is string family)
                            fonts[box] = family;
                    }
                    catch (COMException) { }
                    catch (ElementNotAvailableException) { }
                    catch (InvalidOperationException) { }
                }
            }
        }
        catch (COMException) { }
        catch (ElementNotAvailableException) { }
        catch (InvalidOperationException) { }

        return results;
    }

    // UIA's IsOffscreen can stay false for native controls that AutoScroll has
    // moved outside their parent's client area. Check those controls directly
    // against the client rect of each visible native ancestor, expressed in
    // screen coordinates to match the element's bounding rectangle.
    private static bool IsNativeChildInsideVisibleAncestors(
        IntPtr targetWindow, IntPtr child, System.Drawing.Rectangle box)
    {
        if (child == IntPtr.Zero || child == targetWindow)
            return true; // virtual elements and the root have no child HWND to clip

        if (!IsChild(targetWindow, child))
            return true; // only native children of the target window are clipped by it

        if (!IsWindowVisible(child))
            return false;

        IntPtr current = child;
        while (current != targetWindow)
        {
            IntPtr parent = GetParent(current);
            if (parent == IntPtr.Zero)
                return false;

            if (IsWindowVisible(parent))
            {
                if (!GetClientRect(parent, out RECT client))
                    return false;

                var origin = new POINT();
                if (!ClientToScreen(parent, ref origin))
                    return false;

                int left = origin.X + client.Left;
                int top = origin.Y + client.Top;
                int right = origin.X + client.Right;
                int bottom = origin.Y + client.Bottom;

                if (box.Left < left || box.Top < top ||
                    box.Right > right || box.Bottom > bottom)
                    return false;
            }

            current = parent;
        }

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);
}

