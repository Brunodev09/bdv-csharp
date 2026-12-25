using BdvEngine.CanvasRaster;

namespace BdvEngine;

public sealed partial class Canvas2D
{
    /// <summary>What a canvas draws with, kept from one drawing to the next so that a drawing leaves no garbage. It is made
    /// with the first drawing: a canvas that only holds a finished picture (<see cref="FromImage"/>, <c>putImageData</c>)
    /// needs none of it, and it is larger than most small pictures.</summary>
    private sealed class DrawingTools
    {
        public readonly Scan Scan = new(), LayerScan = new();
        public readonly Stroker Stroker = new();
        public readonly Dasher Dasher = new();
        public readonly PathData TmpB = new(), TmpC = new(), OutH = new(), Outline = new();
        public readonly PathData ImgRect = new(), TextTmp = new(), TextOutline = new(), TextBoth = new();
        public readonly SolidSrcOverBlitter Solid = new();
        public readonly PipelineBlitter Pipe = new(), PipeImg = new();
        public readonly MaskBlitter ClipBlitter = new();
        public readonly CoverageBlitter CoverageBlitter = new();
        public readonly LutBlitter LutBlitter = new();
    }

    /// <summary><c>BDV_CANVAS_TOOLS=eager</c>: every canvas makes its tools at once, as before (to compare).</summary>
    private static readonly bool _toolsAtOnce = Environment.GetEnvironmentVariable("BDV_CANVAS_TOOLS") == "eager";

    private DrawingTools? _toolsMade;
    private DrawingTools Tools => _toolsMade ?? MakeTools();

    private DrawingTools MakeTools()
    {
        _toolsMade = new DrawingTools();
        SizeTools();
        return _toolsMade;
    }

    /// <summary>The canvas has another size.</summary>
    private void SizeTools()
    {
        if (_toolsMade == null)
            return;
        _toolsMade.Scan.Width = _w;
        _toolsMade.Scan.Height = _h;
    }

    private Scan _scan => Tools.Scan;
    private Scan _layerScan => Tools.LayerScan;
    private Stroker _stroker => Tools.Stroker;
    private Dasher _dasher => Tools.Dasher;
    private PathData _tmpB => Tools.TmpB;
    private PathData _tmpC => Tools.TmpC;
    private PathData _outH => Tools.OutH;
    private PathData _outline => Tools.Outline;
    private PathData _imgRect => Tools.ImgRect;
    private PathData _textTmp => Tools.TextTmp;
    private PathData _textOutline => Tools.TextOutline;
    private PathData _textBoth => Tools.TextBoth;
    private SolidSrcOverBlitter _solid => Tools.Solid;
    private PipelineBlitter _pipe => Tools.Pipe;
    private PipelineBlitter _pipeImg => Tools.PipeImg;
    private MaskBlitter _clipBlitter => Tools.ClipBlitter;
    private CoverageBlitter _gpuCovBlitter => Tools.CoverageBlitter;
    private LutBlitter _lutBlitter => Tools.LutBlitter;
}
