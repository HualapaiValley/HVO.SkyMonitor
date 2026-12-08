using System.Globalization;

namespace HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;

internal sealed class BuilderCanvasLayout
{
    internal const int Width = 1812;
    private const int NodeWidth = 160;
    private const int Pitch = 178;
    private const int Row = 100;
    private const int Margin = 16;

    internal sealed record Band(BuilderSlot Slot, int X, int Y, int Columns, int Rows, string Hint)
    {
        public int Width => Columns * Pitch;
        public int Height => Rows * Row + 30;
        public string Style => Box(X, Y, Width, Height);
    }

    public IReadOnlyList<Band> Bands { get; }

    public BuilderCanvasLayout(BuilderDraft draft)
    {
        var upper = Math.Max(Rows(BuilderSlot.Pre, 2), Rows(BuilderSlot.Presentation, 3));
        var spine = Margin + upper * Row + 47;
        var lower = spine + Row + 47;
        var host = lower + Math.Max(Rows(BuilderSlot.Analysis, 3),
            Math.Max(Rows(BuilderSlot.Post, 2), Rows(BuilderSlot.Outputs, 3))) * Row + 47;
        Bands =
        [
            new(BuilderSlot.Pre, Margin + Pitch, Margin, 2, Rows(BuilderSlot.Pre, 2), "after Raw Frame / beside Calibration"),
            new(BuilderSlot.Presentation, Margin + Pitch * 4, Margin, 3, Rows(BuilderSlot.Presentation, 3), "layer group · fan-in to Overlay manifest and Materializer"),
            new(BuilderSlot.Spine, Margin, spine, 10, 1, "fixed order"),
            new(BuilderSlot.Analysis, Margin + Pitch * 2, lower, 3, Rows(BuilderSlot.Analysis, 3), "reads Raw Frame / Projected scene"),
            new(BuilderSlot.Post, Margin + Pitch * 5, lower, 2, Rows(BuilderSlot.Post, 2), "after Materializer"),
            new(BuilderSlot.Outputs, Margin + Pitch * 7, lower, 3, Rows(BuilderSlot.Outputs, 3), "after Local / Archive storage"),
            new(BuilderSlot.Host, Margin, host, 10, 1, "instance settings · separate from the graph revision")
        ];

        int Rows(BuilderSlot slot, int columns)
            => 1 + (draft.Nodes.Where(node => node.Slot == slot).Select(static node => node.Cell).DefaultIfEmpty(-1).Max() + 1) / columns;
    }

    public int Height => Bands[^1].Y + Bands[^1].Height + Margin;

    public (int X, int Y) Position(BuilderNode node)
    {
        var band = Bands.First(item => item.Slot == node.Slot);
        return (band.X + 9 + node.Cell % band.Columns * Pitch, band.Y + 28 + node.Cell / band.Columns * Row);
    }

    public string NodeStyle(BuilderNode node)
    {
        var (x, y) = Position(node);
        return Box(x, y, NodeWidth, 78) + $"--module-color:{BuilderModuleCatalog.Color(node.Module.Category)}";
    }

    public string DropStyle(Band band, int cell) =>
        Box(band.X + 9 + cell % band.Columns * Pitch, band.Y + 28 + cell / band.Columns * Row, NodeWidth, 78);

    public string Path(BuilderNode source, BuilderNode target)
    {
        var (x1, y1) = Position(source);
        var (x2, y2) = Position(target);
        x1 += NodeWidth;
        y1 += 57;
        y2 += 57;
        var group = Bands.First(static band => band.Slot == BuilderSlot.Presentation);
        if (source.Slot == BuilderSlot.Presentation && target.Module.Alias is "OverlayManifest" or "PresentationMaterializer")
        {
            var (outX, outY) = PresentationOutput;
            return $"M {x1},{y1} {Curve(x1, y1, outX, outY)} {Curve(outX, outY, x2, y2)}";
        }
        if (target.Slot == BuilderSlot.Presentation && source.Slot != BuilderSlot.Presentation)
        {
            var inY = PresentationInputY(source);
            return $"M {x1},{y1} {Curve(x1, y1, group.X, inY)} {Curve(group.X, inY, x2, y2)}";
        }
        return $"M {x1},{y1} {Curve(x1, y1, x2, y2)}";
    }

    public (int X, int Y) PresentationOutput
    {
        get
        {
            var group = Bands.First(static band => band.Slot == BuilderSlot.Presentation);
            return (group.X + group.Width, group.Y + group.Height / 2);
        }
    }

    public int PresentationInputY(BuilderNode source)
    {
        var group = Bands.First(static band => band.Slot == BuilderSlot.Presentation);
        var offset = source.Module.Output switch { "scene" => 0, "assessment" => 1, "preview" => 2, _ => 3 };
        return group.Y + 35 + offset * 17;
    }

    private static string Curve(int x1, int y1, int x2, int y2)
    {
        var bend = Math.Max(24, Math.Abs(x2 - x1) / 2);
        return FormattableString.Invariant($"C {x1 + bend},{y1} {x2 - bend},{y2} {x2},{y2}");
    }

    public static string PortColor(BuilderNode node) => node.Module.Output switch
    {
        "frame" => "#58a6ff",
        "calibrated" => "#39c5cf",
        "stack" => "#3fb950",
        "preview" or "manifest" => "#e3b341",
        "scene" or "prediction" => "#bc8cff",
        "assessment" => "#f778ba",
        "layer" => "#ffa657",
        "image" => "#e6edf3",
        _ => BuilderModuleCatalog.Color(node.Module.Category)
    };

    private static string Box(int x, int y, int width, int height)
        => string.Create(CultureInfo.InvariantCulture, $"left:{x}px;top:{y}px;width:{width}px;height:{height}px;");
}
