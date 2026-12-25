using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace MoogleMap.Rendering;

/// <summary>
/// Shows one drawing through several pieces of the screen: the vertices are built once and only the
/// draw commands are repeated, each with its own clip rect.
/// </summary>
public static class ClippedPieces
{
    /// <summary>Indices culled together. A multiple of 3, so triangles stay whole.</summary>
    private const int Chunk = 600;
    /// <summary>Longest run of culled chunks still drawn rather than split into another command.</summary>
    private const int Gap = 4;

    private static readonly List<ImDrawCmd> Source = [];
    private static readonly List<ImDrawCmd> Repeated = [];
    private static readonly List<(Vector2 Min, Vector2 Max)> Bounds = [];

    /// <returns>The first draw command, for <see cref="End"/>.</returns>
    public static int Begin(ImDrawListPtr dl, Vector2 min, Vector2 max)
    {
        dl.PushClipRect(min, max, true);
        // PushClipRect may reuse the current command, which can hold someone else's shapes.
        dl.AddDrawCmd();
        return dl.CmdBuffer.Size - 1;
    }

    /// <summary>Swaps the commands since <see cref="Begin"/> for one set per piece.</summary>
    public static unsafe void End(ImDrawListPtr dl, int first, IReadOnlyList<(Vector2 Min, Vector2 Max)> pieces)
    {
        Source.Clear();
        Repeated.Clear();
        for (var i = first; i < dl.CmdBuffer.Size; i++)
            if (dl.CmdBuffer.Data[i].ElemCount > 0)
                Source.Add(dl.CmdBuffer.Data[i]);

        foreach (var command in Source)
        {
            Measure(dl, command);
            foreach (var (min, max) in pieces)
                Repeat(command, min, max);
        }

        var end = first + Repeated.Count;
        if (dl.CmdBuffer.Size > end)
            dl.CmdBuffer.Resize(end);
        while (dl.CmdBuffer.Size < end)
            dl.AddDrawCmd();
        for (var i = 0; i < Repeated.Count; i++)
            dl.CmdBuffer.Data[first + i] = Repeated[i];

        // ImGui appends to the last command, so leave it an empty one.
        dl.AddDrawCmd();
        dl.PopClipRect();
    }

    private static unsafe void Measure(ImDrawListPtr dl, in ImDrawCmd command)
    {
        Bounds.Clear();
        var vertices = dl.VtxBuffer.Data + command.VtxOffset;
        var indices = new ReadOnlySpan<ushort>(dl.IdxBuffer.Data + command.IdxOffset, (int)command.ElemCount);
        for (var at = 0; at < indices.Length; at += Chunk)
        {
            int lo = ushort.MaxValue, hi = 0;
            foreach (var index in indices.Slice(at, Math.Min(Chunk, indices.Length - at)))
            {
                lo = Math.Min(lo, index);
                hi = Math.Max(hi, index);
            }

            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            for (var v = lo; v <= hi; v++)
            {
                var position = vertices[v].Pos;
                min = Vector2.Min(min, position);
                max = Vector2.Max(max, position);
            }
            Bounds.Add((min, max));
        }
    }

    private static void Repeat(in ImDrawCmd command, Vector2 min, Vector2 max)
    {
        var clip = command.ClipRect;
        clip = new Vector4(Math.Max(clip.X, min.X), Math.Max(clip.Y, min.Y), Math.Min(clip.Z, max.X), Math.Min(clip.W, max.Y));
        if (clip.Z <= clip.X || clip.W <= clip.Y) return;

        int from = -1, last = -1;
        for (var i = 0; i < Bounds.Count; i++)
        {
            var (lo, hi) = Bounds[i];
            if (hi.X < clip.X - 1f || lo.X > clip.Z + 1f || hi.Y < clip.Y - 1f || lo.Y > clip.W + 1f) continue;
            if (from >= 0 && i - last > Gap)
            {
                Add(command, clip, from, last);
                from = i;
            }
            if (from < 0) from = i;
            last = i;
        }
        if (from >= 0) Add(command, clip, from, last);
    }

    private static void Add(ImDrawCmd command, Vector4 clip, int from, int last)
    {
        var start = (uint)(from * Chunk);
        var end = Math.Min(command.ElemCount, (uint)((last + 1) * Chunk));
        command.ClipRect = clip;
        command.IdxOffset += start;
        command.ElemCount = end - start;
        Repeated.Add(command);
    }
}
