using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using MoogleMap.UI;

namespace MoogleMap.Windows;

/// <summary>
/// Base window class with ImGui support.
/// Applies the MoogleMap theme around every window so the frame, title bar and
/// scrollbars share the same look as the content.
/// </summary>
public abstract class Window : IDisposable
{
    protected string WindowName { get; }

    private bool isOpen = false;

    public bool IsOpen
    {
        get => isOpen;
        set => isOpen = value;
    }

    protected ImGuiWindowFlags WindowFlags { get; set; } = ImGuiWindowFlags.None;
    protected Vector2? Size { get; set; } = null;
    protected Vector2? SizeConstraintMin { get; set; } = null;
    protected Vector2? SizeConstraintMax { get; set; } = null;
    public float? BgAlpha { get; set; } = null;

    /// <summary>Paints the themed gradient backdrop behind the contents.</summary>
    protected bool DrawBackdrop { get; set; } = true;

    /// <summary>Called the frame the user closes the window with its title-bar button.</summary>
    protected virtual void OnClosed() { }

    protected Window(string name)
    {
        WindowName = name;
    }

    public void Draw()
    {
        if (!IsOpen) return;

        try
        {
            // The theme has to be pushed before Begin so the window chrome picks it up.
            using var theme = Theme.Push();

            if (SizeConstraintMin.HasValue && SizeConstraintMax.HasValue)
            {
                ImGui.SetNextWindowSizeConstraints(SizeConstraintMin.Value, SizeConstraintMax.Value);
            }

            if (Size.HasValue)
            {
                ImGui.SetNextWindowSize(Size.Value, ImGuiCond.FirstUseEver);
            }

            if (BgAlpha.HasValue && !Theme.Native)
            {
                ImGui.SetNextWindowBgAlpha(BgAlpha.Value);
            }

            var wasOpen = isOpen;

            if (ImGui.Begin(WindowName, ref isOpen, WindowFlags))
            {
                // Contents are guarded separately so a draw error can never skip End()
                // and leave ImGui's window stack unbalanced.
                try
                {
                    if (DrawBackdrop)
                        Theme.DrawWindowBackdrop();

                    DrawContents();
                }
                catch (Exception ex)
                {
                    Plugin.Log.Error(ex, "Error drawing contents of {WindowName}", WindowName);
                }
            }
            ImGui.End();

            if (wasOpen && !isOpen)
                OnClosed();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error drawing window {WindowName}", WindowName);
        }
    }

    protected abstract void DrawContents();

    public virtual void Dispose()
    {
    }
}
