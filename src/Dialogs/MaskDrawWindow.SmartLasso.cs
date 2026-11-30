using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HandPegApp.Compositor;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;

namespace HandPegApp;

// ----- Smart Lasso: circle to cut out (Pass 6.0B) -----
//
// Circle a subject or a HUD element roughly, or click it: the still goes to HandPeg.AiWorker.exe once (SegmentEmbed: NV12 in the
// payload, longest side 1024, cached there under the still's key so refinements only decode), then the prompt (SegmentDecode: the
// circle's box and centre, or the click; Shift+click adds a point, Ctrl+click removes) comes back as a mask. MaskStore.TraceOutlines turns
// it into a few editable outlines (Marching Squares + Ramer-Douglas-Peucker) placed on the current piece as one undo step; Apply stores
// them as "drawn:..." text in its single Edit(). The model is EdgeSAM or SAM-2 by device tier (AiModels.PickSegmentation). Without the
// worker or the model the circle itself becomes the outline, so the tool always draws. The cache is told to forget the previous still on a
// new one and everything when the window closes.

public sealed partial class MaskDrawWindow
{
    /// <summary>A stroke shorter than this many screen pixels is a click.</summary>
    private const double LassoClickFrom = 6;

    /// <summary>The longest side of the still sent to the worker (SAM's input side).</summary>
    private const int LassoSide = AiControlLayout.SegmentSide;

    /// <summary>
    /// Pass 6.0.1: a model's first embed on an AI worker (DirectML compiles its graph; again after a restart) is given
    /// <see cref="FirstEmbedWithin"/>; later embeds <see cref="EmbedWithin"/>; prompts <see cref="DecodeWithin"/>.
    /// </summary>
    internal static readonly TimeSpan FirstEmbedWithin = TimeSpan.FromSeconds(60), EmbedWithin = TimeSpan.FromSeconds(20), DecodeWithin = TimeSpan.FromSeconds(5);

    /// <summary>The worker's own message shown on the status line, at most this many characters (all of it is logged).</summary>
    internal const int LassoMessageChars = 96;

    // Models that embedded a still, by the AI worker generation that compiled them (UI thread): later embeds on that worker get EmbedWithin.
    private static readonly HashSet<(int Generation, AiModelId Model)> WarmLassoModels = [];

    private readonly LassoEmbedGate _lassoEmbeds = new();
    private LassoOverlay? _lasso;
    private (long Key, byte[] Nv12, int Width, int Height)? _lassoPicture;
    private long _lassoEmbedded;
    private AiModelId _lassoModel;
    private readonly List<AiSegmentPrompt> _lassoPrompts = [];
    private int _lassoPlaced, _lassoTicket;
    private CancellationTokenSource? _lassoCancel;
    private Border? _lassoBusyCard;
    private TextBlock? _lassoBusyText;
    private ProgressBar? _lassoBusyProgress;
    private Button? _lassoCancelButton;

    /// <summary>
    /// Places traced outlines (source pixels) on the current piece as one undo step, first taking back the last <paramref name="replacing"/>
    /// shapes a previous Smart Lasso placed; <paramref name="placed"/> true when done (implemented beside ShapeSurface).
    /// </summary>
    partial void PlaceOutlines(List<List<Point>> outlines, int replacing, ref bool placed);

    /// <summary>Adds the Smart Lasso's overlay above the shapes (off until its tool is chosen).</summary>
    private void InitializeSmartLasso()
    {
        _lasso = new LassoOverlay(_width, _height) { IsHitTestVisible = false };
        _lasso.Stroked += stroke => Faults.Forget(LassoStrokeAsync(stroke), nameof(LassoStrokeAsync));
        _lasso.Clicked += (at, keys) => Faults.Forget(LassoClickAsync(at, keys), nameof(LassoClickAsync));
        _picture.Children.Add(_lasso);
        Closed += (_, _) =>
        {
            DisposeLassoCancel();
            ForgetLassoStill();
        };
    }

    /// <summary>Adds the inline Smart Lasso busy card (progress bar + 1-click Cancel) over the viewport (collapsed until cold download/compile).</summary>
    private void InitializeSmartLassoBusyOverlay(Grid viewHost)
    {
        _lassoBusyText = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 300,
        };
        _lassoCancelButton = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(10, 2, 10, 2),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Cancel Smart Lasso operation",
        };
        AutomationProperties.SetName(_lassoCancelButton, "Cancel Smart Lasso");
        _lassoCancelButton.Click += (_, _) => CancelLasso();

        var header = new DockPanel();
        DockPanel.SetDock(_lassoCancelButton, Dock.Right);
        header.Children.Add(_lassoCancelButton);
        header.Children.Add(_lassoBusyText);

        _lassoBusyProgress = new ProgressBar
        {
            Height = 6,
            Minimum = 0,
            Maximum = 100,
            Margin = new Thickness(0, 6, 0, 0),
            IsIndeterminate = true,
        };

        var stack = new StackPanel { MinWidth = 260 };
        stack.Children.Add(header);
        stack.Children.Add(_lassoBusyProgress);

        _lassoBusyCard = new Border
        {
            Background = UiBrushes.Frozen(0xE8, 0x1E, 0x1E, 0x22),
            BorderBrush = UiBrushes.Frozen(0x2A, 0x2A, 0x30),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 12, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            Child = stack,
        };
        AutomationProperties.SetName(_lassoBusyCard, "Smart Lasso Progress");
        viewHost.Children.Add(_lassoBusyCard);
    }

    private void ShowLassoBusy(string text, double fraction)
    {
        if (_lassoBusyCard is null || _lassoBusyText is null || _lassoBusyProgress is null)
            return;
        _lassoBusyText.Text = text;
        _lassoBusyProgress.IsIndeterminate = fraction < 0 || !double.IsFinite(fraction);
        if (!_lassoBusyProgress.IsIndeterminate)
            _lassoBusyProgress.Value = Math.Clamp(fraction, 0, 1) * 100;
        _lassoBusyCard.Visibility = Visibility.Visible;
    }

    private void HideLassoBusy()
    {
        if (_lassoBusyCard is not null)
            _lassoBusyCard.Visibility = Visibility.Collapsed;
    }

    /// <summary>Cancels any active Smart Lasso cold download or DirectML first-embed compile cleanly.</summary>
    internal void CancelLasso()
    {
        _lassoTicket++;
        DisposeLassoCancel();
        HideLassoBusy();
        if (_lasso is { } overlay)
            overlay.Cursor = null;
        _status.Text = "Smart Lasso cancelled.";
    }

    private void DisposeLassoCancel()
    {
        if (_lassoCancel is not { } cts)
            return;
        _lassoCancel = null;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    /// <summary>Turns the Smart Lasso tool on (the overlay takes the pointer) or off (the shape tools have it again).</summary>
    private void SetSmartLasso(bool on)
    {
        if (_lasso is null)
            return;
        _lasso.IsHitTestVisible = on;
        if (on)
        {
            _surface.CloseShape();
            _status.Text = "Smart Lasso: circle a subject or click it.";
        }
        else
        {
            ShowHelp();
        }
    }

    private async Task LassoStrokeAsync(IReadOnlyList<Point> stroke)
    {
        var circle = MaskStore.Simplify(stroke, 1.5 * _lasso!.OnePixel);
        if (circle.Count < 3)
            return;
        var bounds = new Rect(circle[0], circle[0]);
        foreach (var p in circle)
            bounds.Union(p);
        var centre = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        _lassoPrompts.Clear();
        _lassoPrompts.Add(Prompt(bounds.TopLeft, 2));
        _lassoPrompts.Add(Prompt(bounds.BottomRight, 3));
        _lassoPrompts.Add(Prompt(centre, 1));
        var (piece, still) = (_surface.CurrentPiece, LassoStillKey());
        var (outcome, outlines) = await SegmentAsync(bounds);
        if (outcome == LassoOutcome.Cancelled || !SameLassoTarget(piece, still))
            return;
        Place(outcome == LassoOutcome.Outlines ? outlines! : [circle], 0);
    }

    private async Task LassoClickAsync(Point at, ModifierKeys keys)
    {
        var refine = _lassoPlaced > 0 && (keys.HasFlag(ModifierKeys.Shift) || keys.HasFlag(ModifierKeys.Control));
        if (!refine)
            _lassoPrompts.Clear();
        _lassoPrompts.Add(Prompt(at, keys.HasFlag(ModifierKeys.Control) ? 0 : 1));
        var (piece, still) = (_surface.CurrentPiece, LassoStillKey());
        var (outcome, outlines) = await SegmentAsync(null);
        if (outcome == LassoOutcome.Cancelled || !SameLassoTarget(piece, still))
            return;
        if (outcome == LassoOutcome.Outlines)
            Place(outlines!, refine ? _lassoPlaced : 0);
        else if (outcome == LassoOutcome.Fallback && !refine)
            _status.Text = AppSettings.Current.AiWorkerEnabled ? "Smart Lasso needs its AI model here: circle the area instead." : "Smart Lasso: AI features are off; circle instead.";
    }

    /// <summary>
    /// What a segmentation came to: outlines to place, the caller's fallback (no worker, model or still), a worker answer without a mask
    /// (Failed: the status line already says why, in the worker's words), or nothing at all.
    /// </summary>
    private enum LassoOutcome
    {
        Outlines,
        Fallback,
        Failed,

        /// <summary>Superseded by a newer request or the window closing: its result belongs to nothing and is never placed.</summary>
        Cancelled,
    }

    // True while the piece and the still a request was made for are still current (a result for another is dropped, not placed there).
    private bool SameLassoTarget(int piece, long still) => !_closing.IsCancellationRequested && _surface.CurrentPiece == piece && LassoStillKey() == still;

    private long LassoStillKey() => _still.Source is BitmapSource still && still.PixelWidth > 0 && still.PixelHeight > 0 ? LassoKey(still) : 0;

    // A SAM prompt point in the worker's picture pixels.
    private AiSegmentPrompt Prompt(Point source, int label)
    {
        var (w, h) = _lassoPicture is { } picture ? (picture.Width, picture.Height) : LassoSize();
        return new AiSegmentPrompt((float)(source.X / _width * w), (float)(source.Y / _height * h), label);
    }

    private void Place(List<List<Point>> outlines, int replacing)
    {
        var placed = false;
        if (outlines.Count > 0)
            PlaceOutlines(outlines, replacing, ref placed);
        if (!placed)
        {
            _status.Text = "Smart Lasso could not place the outline.";
            return;
        }

        _lassoPlaced = outlines.Count;
    }

    /// <summary>
    /// Segments the still with the current prompts: the outlines in source pixels (clipped to <paramref name="within"/> grown by a tenth
    /// when given); Fallback when the worker, its model or the still is not there (the caller keeps its fallback); Cancelled when a newer
    /// request superseded this one or the window is closing.
    /// </summary>
    private async Task<(LassoOutcome Outcome, List<List<Point>>? Outlines)> SegmentAsync(Rect? within)
    {
        if (!AppSettings.Current.AiWorkerEnabled || _lassoPrompts.Count == 0 || TakeLassoPixels() is not { } pixels)
            return (LassoOutcome.Fallback, null);
        var ticket = ++_lassoTicket;
        DisposeLassoCancel();
        var lassoCancel = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _lassoCancel = lassoCancel;
        var clock = Stopwatch.StartNew();
        _status.Text = "Smart Lasso: segmenting...";

        // Only the WPF read (TakeLassoPixels) runs on the UI thread; a new still's NV12 conversion runs on the thread pool.
        var picture = pixels.Nv12 is { } ready ? (pixels.Key, Nv12: ready, pixels.Width, pixels.Height)
            : (pixels.Key, Nv12: await Task.Run(() => Nv12Of(pixels.Bgra!, pixels.Width, pixels.Height)), pixels.Width, pixels.Height);
        if (ticket != _lassoTicket || _closing.IsCancellationRequested)
            return (LassoOutcome.Cancelled, null);
        _lassoPicture = picture;
        if (lassoCancel.IsCancellationRequested)
            return (LassoOutcome.Cancelled, null);
        var host = AiWorkerHost.Shared;
        var model = AiModels.PickSegmentation(AppSettings.Current.SmartLassoModel, host.Placement, BigCard());
        AiJobResult decode;
        for (var attempt = 0; ; attempt++)
        {
            if (_lassoEmbedded != picture.Key || _lassoModel != model)
            {
                var request = new AiJobRequest(AiJobKind.SegmentEmbed, model, picture.Key, picture.Width, picture.Height, Param1: _lassoEmbedded != 0 ? 1 : 0,
                    Input: picture.Nv12);
                if (await EmbedAsync(request, picture.Key, model, ticket) is not { } embed)
                    return (LassoOutcome.Cancelled, null);

                // First use: the model or ONNX Runtime is not downloaded yet. Install both (AiDownloads, the thread pool), then ask once more.
                if (embed.Status == AiJobStatus.ModelMissing
                    || embed.Status == AiJobStatus.Failed && !System.IO.File.Exists(System.IO.Path.Combine(AiModels.RuntimeFolder, "onnxruntime.dll")))
                {
                    var installed = await InstallLassoAsync(model, ticket);
                    if (ticket != _lassoTicket || _closing.IsCancellationRequested || lassoCancel.IsCancellationRequested)
                        return (LassoOutcome.Cancelled, null);
                    if (installed)
                    {
                        _status.Text = "Smart Lasso: segmenting...";
                        if (await EmbedAsync(request, picture.Key, model, ticket) is not { } again)
                            return (LassoOutcome.Cancelled, null);
                        embed = again;
                    }
                }

                if (embed.Status != AiJobStatus.Done)
                {
                    _status.Text = LassoFailed(AiJobKind.SegmentEmbed, embed.Status, embed.Message, model, clock);
                    return (LassoOutcome.Failed, null);
                }
            }

            var prompts = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_lassoPrompts)).ToArray();
            decode = await host.RunAsync(new AiJobRequest(AiJobKind.SegmentDecode, model, picture.Key, picture.Width, picture.Height, Input: prompts), DecodeWithin, lassoCancel.Token);
            if (ticket != _lassoTicket || _closing.IsCancellationRequested || lassoCancel.IsCancellationRequested)
                return (LassoOutcome.Cancelled, null);
            if (decode.Status == AiJobStatus.NoEmbedding)
                _lassoEmbedded = 0;

            // Review A1-1: the worker no longer holds the still (A, B, then A again joining the first A: B's embed, queued before this decode,
            // forgot A with Param1 1), so this request embeds it once more and decodes once more.
            if (!LassoEmbedAgain(decode.Status, attempt))
                break;
        }

        if (decode.Status != AiJobStatus.Done || decode.Output.Length < picture.Width * picture.Height)
        {
            var (status, message) = decode.Status == AiJobStatus.Done
                ? (AiJobStatus.Failed, string.Create(CultureInfo.InvariantCulture, $"mask of {decode.Output.Length} bytes for {picture.Width} x {picture.Height}"))
                : (decode.Status, decode.Message);
            _status.Text = LassoFailed(AiJobKind.SegmentDecode, status, message, model, clock);
            return (LassoOutcome.Failed, null);
        }

        var mask = MemoryMarshal.TryGetArray(decode.Output, out var segment) && segment.Array is { } backing && segment.Offset == 0 && segment.Count == backing.Length
            ? backing
            : decode.Output.ToArray();
        if (within is { } box)
            KeepWithin(mask, picture.Width, picture.Height, box);
        var outlines = MaskStore.TraceOutlines(mask, picture.Width, picture.Height, most: 4)
            .Select(o => o.Select(p => new Point(p.X * _width, p.Y * _height)).ToList()).ToList();
        _status.Text = outlines.Count == 0
            ? "Smart Lasso found nothing there."
            : string.Create(CultureInfo.InvariantCulture, $"Smart Lasso: {outlines.Count} outline{(outlines.Count == 1 ? "" : "s")}, {clock.ElapsedMilliseconds} ms ({AiModels.Of(model).Label}).");
        return outlines.Count == 0 ? (LassoOutcome.Fallback, null) : (LassoOutcome.Outlines, outlines);
    }

    // Smart Lasso's first use: downloads the model and ONNX Runtime (AiDownloads: the thread pool, shared with an install already running),
    // surfacing progress inline and in the top-bar Activity popover; true once both are there. Cancelling stops the download cleanly.
    private async Task<bool> InstallLassoAsync(AiModelId model, long ticket)
    {
        var label = AiModels.Of(model).Label;
        var cancel = _lassoCancel?.Token ?? _closing.Token;
        _status.Text = "Smart Lasso: downloading " + label + "...";
        ShowLassoBusy("Downloading " + label + "...", -1);
        var progress = new Progress<InstallProgress>(p =>
        {
            if (ticket == _lassoTicket && !_closing.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                _status.Text = "Smart Lasso: " + p.Text;
                ShowLassoBusy(p.Text, p.Fraction);
            }
        });
        try
        {
            return await AiDownloads.EnsureAsync(model, progress, cancel);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (ticket == _lassoTicket)
                HideLassoBusy();
        }
    }

    /// <summary>
    /// The still's embedding (Pass 6.0.1 / v6.1.0): joins one in flight for the same still and model (LassoEmbedGate: a second click never
    /// queues a second embed behind the first), else posts it with <see cref="FirstEmbedWithin"/> for a model's first embed this session.
    /// A cold first embed shows both the inline busy indicator + Cancel button and a cancellable top-bar Activity row (working cursor,
    /// elapsed seconds). A Done embed marks the still embedded whoever asked (the worker keeps it under the still's key). Null: cancelled,
    /// superseded by a newer request, or the window closing.
    /// </summary>
    private async Task<AiJobResult?> EmbedAsync(AiJobRequest request, long key, AiModelId model, int ticket)
    {
        var host = AiWorkerHost.Shared;
        var cold = LassoModelCold(host.State is AiWorkerState.Ready or AiWorkerState.Busy, host.Generation, model, WarmLassoModels);
        var cancelSource = _lassoCancel;
        var token = cancelSource?.Token ?? _closing.Token;
        var job = _lassoEmbeds.Run(key, model, () => AiWorkerHost.Shared.RunAsync(request, EmbedTimeout(cold), token), out _);
        var readyOnDisk = AiModels.Installed(model) && System.IO.File.Exists(System.IO.Path.Combine(AiModels.RuntimeFolder, "onnxruntime.dll"));
        DispatcherTimer? ticker = null;
        using var tracked = cold && readyOnDisk
            ? WorkScheduler.Track(new WorkSpec($"Smart Lasso: preparing {AiModels.Of(model).Label}", WorkLane.Interactive) { Key = $"smart-lasso-compile:{model}" }, cancelSource)
            : null;
        if (cold && _lasso is { } overlay)
        {
            var (waited, label) = (Stopwatch.StartNew(), AiModels.Of(model).Label);
            overlay.Cursor = Cursors.AppStarting;
            _status.Text = "Smart Lasso: preparing " + label + "...";
            if (readyOnDisk)
                ShowLassoBusy($"Preparing {label} (DirectML)...", -1);
            tracked?.Report(-1, "Compiling DirectML graph...");
            ticker = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
            {
                if (ticket == _lassoTicket && !_closing.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    var elapsed = string.Create(CultureInfo.InvariantCulture, $"Smart Lasso: preparing {label}... {waited.Elapsed.TotalSeconds:0} s");
                    _status.Text = elapsed;
                    if (readyOnDisk)
                        ShowLassoBusy(elapsed, -1);
                    tracked?.Report(-1, string.Create(CultureInfo.InvariantCulture, $"Compiling DirectML graph... {waited.Elapsed.TotalSeconds:0} s"));
                }
            }, Dispatcher);
        }

        AiJobResult result;
        try
        {
            result = token.CanBeCanceled ? await job.WaitAsync(token) : await job;
        }
        catch (OperationCanceledException)
        {
            tracked?.Complete(WorkState.Cancelled, "Cancelled");
            if (ticket == _lassoTicket && !_closing.IsCancellationRequested)
                _status.Text = "Smart Lasso cancelled.";
            return null;
        }
        finally
        {
            ticker?.Stop();
            if (ticker is not null && _lasso is { } shown)
                shown.Cursor = null;
            if (ticket == _lassoTicket)
                HideLassoBusy();
        }

        tracked?.Complete(
            result.Status == AiJobStatus.Done ? WorkState.Done
            : result.Status == AiJobStatus.Cancelled || token.IsCancellationRequested ? WorkState.Cancelled
            : WorkState.Failed,
            result.Status == AiJobStatus.Done ? "Ready" : result.Message);

        // Warm for the worker that compiled it only: a restarted worker (a new Generation) compiles again, and a timeout leaves it cold.
        var served = AiWorkerHost.Shared.Generation;
        if (result.Status == AiJobStatus.Done)
        {
            WarmLassoModels.RemoveWhere(warm => warm.Generation != served);
            WarmLassoModels.Add((served, model));
            (_lassoEmbedded, _lassoModel) = (key, model);
        }
        else if (result.Status is AiJobStatus.TimedOut or AiJobStatus.WorkerLost)
        {
            WarmLassoModels.Remove((served, model));
        }

        if (token.IsCancellationRequested && !_closing.IsCancellationRequested)
        {
            if (ticket == _lassoTicket)
                _status.Text = "Smart Lasso cancelled.";
            return null;
        }

        return ticket != _lassoTicket || _closing.IsCancellationRequested ? null : result;
    }

    /// <summary>
    /// Review A1-1: true when a decode answered NoEmbedding on a request's first attempt (another still's embed forgot this one first): the
    /// request embeds the still again and decodes once more; a second NoEmbedding is the request's failure. Pure; goldens.
    /// </summary>
    internal static bool LassoEmbedAgain(AiJobStatus decode, int attempt) => decode == AiJobStatus.NoEmbedding && attempt == 0;

    /// <summary>
    /// True while <paramref name="model"/> is cold for the AI worker: none running (the next one starts and compiles it), or the running
    /// one (<paramref name="generation"/>) has not embedded with it yet. Pure; goldens.
    /// </summary>
    internal static bool LassoModelCold(bool workerRunning, int generation, AiModelId model, IReadOnlySet<(int Generation, AiModelId Model)> warm) =>
        !workerRunning || !warm.Contains((generation, model));

    /// <summary>An embed's time limit: <see cref="FirstEmbedWithin"/> while the model is cold (its first embed this session), else <see cref="EmbedWithin"/>.</summary>
    internal static TimeSpan EmbedTimeout(bool cold) => cold ? FirstEmbedWithin : EmbedWithin;

    // Logs the worker's whole answer and returns the status line for it (LassoFailureText).
    private static string LassoFailed(AiJobKind kind, AiJobStatus status, string? message, AiModelId model, Stopwatch clock)
    {
        AppLog.Write(FormattableString.Invariant($"Smart Lasso: {kind} {status} after {clock.ElapsedMilliseconds} ms ({AiModels.Of(model).Label}): {message}"));
        return LassoFailureText(kind, status, message);
    }

    /// <summary>
    /// The status line for a job the worker answered without a mask: a short reason, then the worker's own message (its first line, at
    /// most <see cref="LassoMessageChars"/>). Unsupported names the model or its mask decoder, never "AI features are off" (that is said
    /// only when the setting is off, LassoClickAsync). Pure; goldens.
    /// </summary>
    internal static string LassoFailureText(AiJobKind kind, AiJobStatus status, string? message)
    {
        var reason = status switch
        {
            AiJobStatus.ModelMissing => "AI model not downloaded",
            AiJobStatus.Unsupported => kind == AiJobKind.SegmentDecode ? "mask decoder unsupported here" : "model unsupported on this device",
            AiJobStatus.TimedOut => "AI worker timed out",
            AiJobStatus.OutOfMemory => "out of GPU memory",
            AiJobStatus.WorkerLost => "AI worker stopped",
            AiJobStatus.NoEmbedding => "picture not ready; try again",
            _ => "AI worker failed",
        };
        var line = (message ?? "").Trim();
        var end = line.IndexOfAny(['\r', '\n']);
        if (end >= 0)
            line = line[..end].TrimEnd();
        if (line.Length > LassoMessageChars)
            line = line[..(LassoMessageChars - 3)].TrimEnd() + "...";
        return line.Length == 0 ? "Smart Lasso: " + reason + "." : "Smart Lasso: " + reason + ": " + line.TrimEnd('.') + ".";
    }

    /// <summary>
    /// Pass 6.0.1: one embed in flight per still and model. <see cref="Run"/> returns the running job for the same still and model
    /// (<c>joined</c>) instead of posting a second one behind it; a finished job is never reused (a failure is asked again). UI thread.
    /// </summary>
    internal sealed class LassoEmbedGate
    {
        // Review F20: every unfinished embed by still and model (not only the newest: A, B, then A again joins the first A), each dropped
        // as it completes (on the thread that completes it, hence the lock).
        private readonly Dictionary<(long Key, AiModelId Model), Task<AiJobResult>> _running = [];

        public Task<AiJobResult> Run(long key, AiModelId model, Func<Task<AiJobResult>> start, out bool joined)
        {
            lock (_running)
            {
                if (_running.TryGetValue((key, model), out var running) && !running.IsCompleted)
                {
                    joined = true;
                    return running;
                }
            }

            joined = false;
            var job = start();
            lock (_running)
                _running[(key, model)] = job;
            _ = job.ContinueWith(done => Forget(key, model, done), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return job;
        }

        /// <summary>Embeds still running (goldens: a finished one is forgotten).</summary>
        internal int Running
        {
            get
            {
                lock (_running)
                    return _running.Count;
            }
        }

        private void Forget(long key, AiModelId model, Task<AiJobResult> done)
        {
            lock (_running)
            {
                if (_running.TryGetValue((key, model), out var job) && ReferenceEquals(job, done))
                    _running.Remove((key, model));
            }
        }
    }

    // Clears the mask outside the circle's box grown by a tenth (a subject far from the circle is not what was meant).
    private void KeepWithin(byte[] mask, int width, int height, Rect box)
    {
        var grow = Math.Max(box.Width, box.Height) * 0.1;
        box.Inflate(grow, grow);
        int left = (int)Math.Floor(box.Left / _width * width), right = (int)Math.Ceiling(box.Right / _width * width);
        int top = (int)Math.Floor(box.Top / _height * height), bottom = (int)Math.Ceiling(box.Bottom / _height * height);
        for (var y = 0; y < height; y++)
        {
            var row = mask.AsSpan(y * width, width);
            if (y < top || y >= bottom)
            {
                row.Clear();
                continue;
            }

            row[..Math.Clamp(left, 0, width)].Clear();
            row[Math.Clamp(right, 0, width)..].Clear();
        }
    }

    // The worker's picture size for the still: longest side LassoSide, even sides (NV12).
    private (int Width, int Height) LassoSize()
    {
        var scale = LassoSide / Math.Max(_width, _height);
        return (Math.Max(2, (int)Math.Round(_width * scale / 2) * 2), Math.Max(2, (int)Math.Round(_height * scale / 2) * 2));
    }

    // The still at LassoSize: its NV12 once made (once per still), else its BGRA pixels for SegmentAsync to convert off the UI thread
    // (Nv12Of); a new still forgets the last one's embedding at its first embed.
    private (long Key, byte[]? Nv12, byte[]? Bgra, int Width, int Height)? TakeLassoPixels()
    {
        if (_still.Source is not BitmapSource still || still.PixelWidth <= 0 || still.PixelHeight <= 0)
            return null;
        var key = LassoKey(still);
        if (_lassoPicture is { } kept && kept.Key == key)
            return (kept.Key, kept.Nv12, null, kept.Width, kept.Height);

        var (w, h) = LassoSize();
        var scaled = new FormatConvertedBitmap(new TransformedBitmap(still, new ScaleTransform((double)w / still.PixelWidth, (double)h / still.PixelHeight)), PixelFormats.Bgra32, null, 0);
        var (pw, ph) = (Math.Min(w, scaled.PixelWidth), Math.Min(h, scaled.PixelHeight));
        var bgra = new byte[w * h * 4];
        scaled.CopyPixels(new Int32Rect(0, 0, pw, ph), bgra, w * 4, 0);
        return (key, null, bgra, w, h);
    }

    // The still's embedding key: its file and moment (never 0, which means every still).
    private long LassoKey(BitmapSource still) =>
        ((long)HashCode.Combine(_stillSource, StillSeconds(), still.PixelWidth, still.PixelHeight) << 1) | 1;

    /// <summary>BGRA to NV12 (full-range BT.601, the matrix the worker undoes): the luma plane, then interleaved Cb Cr at half size.</summary>
    internal static byte[] Nv12Of(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var nv12 = new byte[width * height * 3 / 2];
        var chroma = width * height;
        var rowBytes = width * 4;

        // Single 2-row-at-a-time fixed-point pass (16-bit fractional precision: matches Math.Round within <= 1 LSB, ~6-10x faster than scalar double).
        for (var y = 0; y < height; y += 2)
        {
            var row0 = bgra.Slice(y * rowBytes, rowBytes);
            var dst0 = nv12.AsSpan(y * width, width);
            if (y + 1 < height)
            {
                var row1 = bgra.Slice((y + 1) * rowBytes, rowBytes);
                var dst1 = nv12.AsSpan((y + 1) * width, width);
                var uvRow = nv12.AsSpan(chroma + (y >> 1) * width, width);
                for (var x = 0; x < width; x += 2)
                {
                    var i0 = x * 4;
                    int b00 = row0[i0], g00 = row0[i0 + 1], r00 = row0[i0 + 2];
                    int b01 = row0[i0 + 4], g01 = row0[i0 + 5], r01 = row0[i0 + 6];
                    int b10 = row1[i0], g10 = row1[i0 + 1], r10 = row1[i0 + 2];
                    int b11 = row1[i0 + 4], g11 = row1[i0 + 5], r11 = row1[i0 + 6];

                    dst0[x] = ClampByte((19595 * r00 + 38470 * g00 + 7471 * b00 + 32768) >> 16);
                    dst0[x + 1] = ClampByte((19595 * r01 + 38470 * g01 + 7471 * b01 + 32768) >> 16);
                    dst1[x] = ClampByte((19595 * r10 + 38470 * g10 + 7471 * b10 + 32768) >> 16);
                    dst1[x + 1] = ClampByte((19595 * r11 + 38470 * g11 + 7471 * b11 + 32768) >> 16);

                    var sumR = r00 + r01 + r10 + r11;
                    var sumG = g00 + g01 + g10 + g11;
                    var sumB = b00 + b01 + b10 + b11;
                    // Divided by 4 in fixed-point: coeffs scaled by 65536 / 4 = 16384.
                    uvRow[x] = ClampByte(128 + ((-2765 * sumR - 5427 * sumG + 8192 * sumB + 32768) >> 16));
                    uvRow[x + 1] = ClampByte(128 + ((8192 * sumR - 6860 * sumG - 1332 * sumB + 32768) >> 16));
                }
            }
            else
            {
                for (var x = 0; x < width; x++)
                {
                    var i0 = x * 4;
                    dst0[x] = ClampByte((19595 * row0[i0 + 2] + 38470 * row0[i0 + 1] + 7471 * row0[i0] + 32768) >> 16);
                }
            }
        }

        return nv12;

        static byte ClampByte(int value) => value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)value;
    }

    // SAM-2 on a big discrete card, EdgeSAM elsewhere (Auto by device tier).
    private static bool BigCard() =>
        GpuAdapters.CompositorAdapter is { } card && MemoryTier.IsBigCard(false, card.IsQualcomm, card.DedicatedVideoMemoryMb << 20);

    // The worker forgets this window's stills (never starts the worker for it).
    private void ForgetLassoStill()
    {
        if (_lassoEmbedded == 0 || AiWorkerHost.Shared.State is not (AiWorkerState.Ready or AiWorkerState.Busy))
            return;
        _lassoEmbedded = 0;
        Faults.Forget(AiWorkerHost.Shared.RunAsync(new AiJobRequest(AiJobKind.EvictEmbeddings), TimeSpan.FromSeconds(2)), nameof(ForgetLassoStill));
    }

    /// <summary>
    /// Takes the Smart Lasso's pointer input over the picture (source pixels, the shapes' coordinates): a drag draws the circle, a short
    /// press is a click (with its modifier keys). Draws the circle while it is drawn.
    /// </summary>
    private sealed class LassoOverlay : FrameworkElement
    {
        private readonly List<Point> _stroke = [];
        private ModifierKeys _keys;

        public LassoOverlay(double width, double height) => (Width, Height, Cursor) = (width, height, Cursors.Cross);

        public event Action<IReadOnlyList<Point>>? Stroked;

        public event Action<Point, ModifierKeys>? Clicked;

        /// <summary>Source pixels per screen pixel at the current zoom.</summary>
        public double OnePixel
        {
            get
            {
                var scale = Window.GetWindow(this) is { } window && window.IsAncestorOf(this)
                    ? TransformToAncestor(window).TransformBounds(new Rect(0, 0, 1, 1)).Width
                    : 1;
                return scale > 0 ? 1 / scale : 1;
            }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            _stroke.Clear();
            _stroke.Add(e.GetPosition(this));
            _keys = Keyboard.Modifiers;
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!IsMouseCaptured)
                return;
            var at = e.GetPosition(this);
            if ((at - _stroke[^1]).Length >= OnePixel)
            {
                _stroke.Add(at);
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (!IsMouseCaptured)
                return;
            ReleaseMouseCapture();
            e.Handled = true;
            var start = _stroke[0];
            var reach = _stroke.Max(p => (p - start).Length);
            if (reach < LassoClickFrom * OnePixel || _stroke.Count < 3)
                Clicked?.Invoke(start, _keys);
            else
                Stroked?.Invoke([.. _stroke]);
            _stroke.Clear();
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            // Transparent fill: the whole picture takes the pointer while the tool is on.
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Width, Height));
            if (_stroke.Count < 2)
                return;
            var px = OnePixel;
            var line = new StreamGeometry();
            using (var context = line.Open())
            {
                context.BeginFigure(_stroke[0], false, false);
                context.PolyLineTo(_stroke.Skip(1).ToList(), true, true);
            }

            line.Freeze();
            var (halo, ink) = (new Pen(Brushes.White, 2.5 * px), new Pen(Brushes.DeepSkyBlue, 1.25 * px));
            halo.Freeze();
            ink.Freeze();
            dc.DrawGeometry(null, halo, line);
            dc.DrawGeometry(null, ink, line);
        }
    }
}
