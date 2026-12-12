using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Windows.Graphics.DirectX;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Reeled.Services.Editing;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.UI;

namespace Reeled.Views;

/// <summary>
/// Real-time GPU preview compositor for the Clip Editor.
/// Hardware-decodes active source videos via MediaPlayer FrameServer directly to Win2D surfaces
/// (bypassing MediaPlayerElement / RTMediaFrame and FFmpeg preview transcoding) and composites
/// all video layers, overlays, captions, keyframes, appearances, and effects on the GPU.
/// </summary>
internal sealed class EditorGpuCompositor : IDisposable
{
    internal sealed record TransformOverride(double X, double Y, double Width, double Height, double Angle,
        bool FlipX, bool FlipY);

    private sealed class VideoSlot : IDisposable
    {
        public readonly string Path;
        public readonly MediaPlayer Player;
        public readonly MediaSource Source;
        public CanvasRenderTarget? Target;
        public int TargetWidth;
        public int TargetHeight;
        public volatile bool Opened;
        public volatile bool Failed;
        public volatile bool FrameDirty;
        public volatile bool HasFrame;
        public TimeSpan LastRequestedTime = TimeSpan.MinValue;
        public long LastSeekTicks;
        public volatile bool SeekInFlight;
        public TimeSpan? PendingSeek;
        public long LastUsedTick;
        public CanvasBitmap? FallbackFrame;
        public TimeSpan FallbackTime = TimeSpan.MinValue;
        public CancellationTokenSource? FallbackCts;
        private readonly object slotLock = new();
        private readonly Action notifyFrame;
        private volatile bool disposed;

        public VideoSlot(string path, Action notifyFrame)
        {
            Path = path;
            this.notifyFrame = notifyFrame;
            Player = new MediaPlayer
            {
                AutoPlay = false,
                IsMuted = true,
                IsVideoFrameServerEnabled = true,
                CommandManager = { IsEnabled = false }
            };
            Source = MediaSource.CreateFromUri(new Uri(path));
            Player.MediaOpened += OnOpened;
            Player.MediaFailed += OnFailed;
            Player.VideoFrameAvailable += OnFrameAvailable;
            Player.PlaybackSession.SeekCompleted += OnSeekCompleted;
            Player.Source = Source;
            LastUsedTick = Environment.TickCount64;
        }

        private void OnOpened(MediaPlayer sender, object args)
        {
            if (disposed) return;
            TimeSpan? target;
            lock (slotLock)
            {
                Opened = true;
                target = PendingSeek;
                PendingSeek = null;
            }
            if (target is { } t && t > TimeSpan.FromMilliseconds(20))
            {
                // Seek first and let OnSeekCompleted/OnFrameAvailable trigger draw once the decoded frame is ready,
                // avoiding a blocking UI-thread CopyFrameToVideoSurface stall while MF is still seeking.
                ApplySeek(t);
                return;
            }
            FrameDirty = true;
            notifyFrame();
        }

        private void OnFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            if (disposed) return;
            Failed = true;
            Log.Error($"GPU preview MediaPlayer failed for {Path}", args.ErrorMessage);
            notifyFrame();
        }

        private void OnFrameAvailable(MediaPlayer sender, object args)
        {
            if (disposed) return;
            FrameDirty = true;
            SeekInFlight = false;
            notifyFrame();
        }

        private void OnSeekCompleted(MediaPlaybackSession sender, object args)
        {
            if (disposed) return;
            TimeSpan? next = null;
            lock (slotLock)
            {
                SeekInFlight = false;
                FrameDirty = true;
                if (PendingSeek is { } p && (p - LastRequestedTime).Duration() > TimeSpan.FromMilliseconds(8))
                {
                    next = p;
                    PendingSeek = null;
                }
            }
            if (next is { } n) ApplySeek(n);
            notifyFrame();
        }

        public void Sync(TimeSpan sourceTime, double playbackRate, bool playing)
        {
            if (disposed || Failed) return;
            LastUsedTick = Environment.TickCount64;
            if (sourceTime < TimeSpan.Zero) sourceTime = TimeSpan.Zero;

            if (!Opened)
            {
                lock (slotLock) PendingSeek = sourceTime;
                return;
            }

            try
            {
                var session = Player.PlaybackSession;
                double clampedRate = Math.Clamp(playbackRate, 0.25, 4.0);
                if (Math.Abs(session.PlaybackRate - clampedRate) > 0.01)
                    session.PlaybackRate = clampedRate;

                if (playing)
                {
                    if (session.PlaybackState != MediaPlaybackState.Playing)
                    {
                        if ((session.Position - sourceTime).Duration() > TimeSpan.FromMilliseconds(45))
                            ApplySeek(sourceTime);
                        Player.Play();
                    }
                    else if ((session.Position - sourceTime).Duration() > TimeSpan.FromMilliseconds(280) &&
                             Environment.TickCount64 - LastSeekTicks > 600)
                    {
                        ApplySeek(sourceTime);
                    }
                }
                else
                {
                    if (session.PlaybackState == MediaPlaybackState.Playing)
                        Player.Pause();

                    bool moved = LastRequestedTime == TimeSpan.MinValue ||
                        (sourceTime - LastRequestedTime).Duration() > TimeSpan.FromMilliseconds(8);
                    if (moved)
                    {
                        if (SeekInFlight && Environment.TickCount64 - LastSeekTicks < 90)
                        {
                            PendingSeek = sourceTime;
                        }
                        else
                        {
                            ApplySeek(sourceTime);
                        }
                    }
                }
            }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
        }

        public void Pause()
        {
            if (disposed || Failed || !Opened) return;
            try
            {
                if (Player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                    Player.Pause();
            }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
        }

        private void ApplySeek(TimeSpan target)
        {
            if (disposed || Failed || !Opened) return;
            try
            {
                LastRequestedTime = target;
                LastSeekTicks = Environment.TickCount64;
                SeekInFlight = true;
                Player.PlaybackSession.Position = target;
            }
            catch (COMException) { SeekInFlight = false; }
            catch (ObjectDisposedException) { SeekInFlight = false; }
        }

        public CanvasBitmap? CopyLatestFrame(ICanvasResourceCreator device, int desiredWidth, int desiredHeight)
        {
            if (disposed) return null;
            if (Failed) return FallbackFrame;

            desiredWidth = Math.Clamp(desiredWidth, 2, 4096);
            desiredHeight = Math.Clamp(desiredHeight, 2, 4096);

            if (Target == null || TargetWidth != desiredWidth || TargetHeight != desiredHeight)
            {
                Target?.Dispose();
                Target = new CanvasRenderTarget(device, desiredWidth, desiredHeight, 96f);
                TargetWidth = desiredWidth;
                TargetHeight = desiredHeight;
                HasFrame = false;
                FrameDirty = Opened;
            }

            if (Opened && !SeekInFlight && (FrameDirty || !HasFrame))
            {
                try
                {
                    Player.CopyFrameToVideoSurface(Target);
                    FrameDirty = false;
                    HasFrame = true;
                }
                catch (COMException) { }
                catch (ObjectDisposedException) { }
            }

            return HasFrame ? Target : FallbackFrame;
        }

        public void ReleaseGpuResources()
        {
            Target?.Dispose();
            Target = null;
            HasFrame = false;
            FallbackFrame?.Dispose();
            FallbackFrame = null;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { FallbackCts?.Cancel(); FallbackCts?.Dispose(); } catch { }
            try
            {
                Player.MediaOpened -= OnOpened;
                Player.MediaFailed -= OnFailed;
                Player.VideoFrameAvailable -= OnFrameAvailable;
                Player.PlaybackSession.SeekCompleted -= OnSeekCompleted;
                Player.Pause();
                Player.Source = null;
            }
            catch { }
            ReleaseGpuResources();
            var p = Player;
            var s = Source;
            _ = Task.Run(async () =>
            {
                await Task.Delay(250).ConfigureAwait(false);
                try { p.Dispose(); } catch { }
                try { s.Dispose(); } catch { }
            });
        }
    }

    private sealed record CaptionGpuEntry(CanvasBitmap Bitmap, int Width, int Height, string Text);

    private readonly EditRenderer renderer;
    private readonly DispatcherQueue dispatcher;
    private readonly Action requestInvalidate;
    private readonly Action? onAssetBoundsUpdated;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, VideoSlot> videoSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CanvasBitmap> imageBitmaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> loadingImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string, CaptionStyle, LayerAppearance), CaptionGpuEntry> captionBitmaps = new();
    private readonly Dictionary<Guid, CaptionGpuEntry> lastCaptionByElement = new();
    private readonly HashSet<(string, CaptionStyle, LayerAppearance)> loadingCaptions = new();

    private CanvasRenderTarget? sceneTarget;
    private int sceneWidth, sceneHeight;
    private readonly Dictionary<int, CanvasBitmap> fisheyeMaps = new();
    private bool invalidateQueued;
    private bool disposed;

    public EditorGpuCompositor(EditRenderer renderer, DispatcherQueue dispatcher, Action requestInvalidate,
        Action? onAssetBoundsUpdated = null)
    {
        this.renderer = renderer;
        this.dispatcher = dispatcher;
        this.requestInvalidate = requestInvalidate;
        this.onAssetBoundsUpdated = onAssetBoundsUpdated;
    }

    private void NotifyFrameReady()
    {
        if (disposed) return;
        if (Volatile.Read(ref invalidateQueued)) return;
        invalidateQueued = true;
        dispatcher.TryEnqueue(() =>
        {
            invalidateQueued = false;
            if (!disposed) requestInvalidate();
        });
    }

    public void ResetGpuResources()
    {
        sceneTarget?.Dispose();
        sceneTarget = null;
        sceneWidth = sceneHeight = 0;
        foreach (var map in fisheyeMaps.Values) map.Dispose();
        fisheyeMaps.Clear();
        foreach (var slot in videoSlots.Values) slot.ReleaseGpuResources();
        foreach (var bmp in imageBitmaps.Values) bmp.Dispose();
        imageBitmaps.Clear();
        loadingImages.Clear();
        var disposedCaps = new HashSet<CanvasBitmap>();
        foreach (var cap in captionBitmaps.Values)
            if (disposedCaps.Add(cap.Bitmap)) cap.Bitmap.Dispose();
        captionBitmaps.Clear();
        foreach (var cap in lastCaptionByElement.Values)
            if (disposedCaps.Add(cap.Bitmap)) cap.Bitmap.Dispose();
        lastCaptionByElement.Clear();
        loadingCaptions.Clear();
    }

    public void PauseAllVideos()
    {
        foreach (var slot in videoSlots.Values) slot.Pause();
    }

    public bool TryGetCaptionBounds(EditElement item, out int width, out int height)
    {
        var key = CaptionKey(item);
        if (captionBitmaps.TryGetValue(key, out var entry) ||
            (lastCaptionByElement.TryGetValue(item.Id, out entry) &&
             string.Equals(entry.Text, item.Value, StringComparison.Ordinal)))
        {
            width = entry.Width;
            height = entry.Height;
            return true;
        }
        width = height = 0;
        return false;
    }

    public bool TryGetImageDimensions(string path, out int width, out int height)
    {
        if (imageBitmaps.TryGetValue(path, out var bmp))
        {
            width = (int)bmp.SizeInPixels.Width;
            height = (int)bmp.SizeInPixels.Height;
            return width > 0 && height > 0;
        }
        width = height = 0;
        return false;
    }

    public void SyncDecoders(EditSequence sequence, TimeSpan position, bool playing)
    {
        if (disposed || sequence.Duration <= TimeSpan.Zero)
        {
            PauseAllVideos();
            return;
        }

        var activeSlotKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Primary video track segment
        var (segIndex, segStart) = FindSegmentAt(sequence, position);
        if (segIndex >= 0)
        {
            var seg = sequence.Segments[segIndex];
            if (!seg.VideoRemoved)
            {
                string key = SlotKey("main", seg.Source.Path);
                activeSlotKeys.Add(key);
                var slot = GetOrCreateSlot(key, seg.Source.Path);
                var sourceTime = seg.SourceAt(position - segStart);
                if (sourceTime >= seg.Out)
                    sourceTime = seg.Out - TimeSpan.FromTicks(Math.Min(seg.SourceDuration.Ticks, TimeSpan.FromSeconds(1 / Math.Max(1, seg.Source.FrameRate)).Ticks));
                slot.Sync(sourceTime, seg.PlaybackRate, playing);

                if (slot.Failed) RequestFallbackFrame(slot, seg.Source, sourceTime);
            }

            // Pre-warm next segment decoder when approaching a cut boundary
            if (playing && segIndex + 1 < sequence.Segments.Length)
            {
                var segEnd = segStart + seg.Duration;
                if (segEnd - position < TimeSpan.FromSeconds(1.2))
                {
                    var nextSeg = sequence.Segments[segIndex + 1];
                    if (!nextSeg.VideoRemoved && !string.Equals(nextSeg.Source.Path, seg.Source.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        string nextKey = SlotKey("main", nextSeg.Source.Path);
                        activeSlotKeys.Add(nextKey);
                        var nextSlot = GetOrCreateSlot(nextKey, nextSeg.Source.Path);
                        nextSlot.Sync(nextSeg.In, nextSeg.PlaybackRate, playing: false);
                    }
                }
            }
        }

        // 2. Active video overlays
        foreach (var item in sequence.Elements)
        {
            if (item.Kind != ElementKind.Video || item.VisualMedia == null) continue;
            bool visible = item.Start <= position && position < item.End;
            bool approaching = playing && item.Start > position && item.Start - position < TimeSpan.FromSeconds(1.2);
            if (!visible && !approaching) continue;

            string key = SlotKey(item.Id.ToString("N"), item.Value);
            activeSlotKeys.Add(key);
            var slot = GetOrCreateSlot(key, item.Value);
            var sourceTime = visible
                ? item.SourceOffset + (position - item.Start) * item.PlaybackRate
                : item.SourceOffset;
            slot.Sync(sourceTime, item.PlaybackRate, visible && playing);
            if (slot.Failed && visible) RequestFallbackFrame(slot, item.VisualMedia, sourceTime);
        }

        // Pause inactive decoders & prune stale ones
        foreach (var (key, slot) in videoSlots)
        {
            if (!activeSlotKeys.Contains(key)) slot.Pause();
        }
        if (videoSlots.Count > 6)
        {
            var evict = videoSlots.Where(kv => !activeSlotKeys.Contains(kv.Key))
                .OrderBy(kv => kv.Value.LastUsedTick)
                .Take(videoSlots.Count - 6)
                .Select(kv => kv.Key)
                .ToArray();
            foreach (var key in evict)
            {
                videoSlots[key].Dispose();
                videoSlots.Remove(key);
            }
        }
    }

    public void Draw(CanvasControl sender, CanvasDrawEventArgs args, EditSequence sequence, TimeSpan position,
        int previewDivisor, bool playing, Guid? overrideElementId = null, TransformOverride? transformOverride = null,
        double? opacityOverride = null)
    {
        if (disposed || sequence.Duration <= TimeSpan.Zero) return;

        var device = sender;
        var (baseWidth, baseHeight, _) = EditRenderer.FrameSize(sequence.PrimarySource,
            sequence.Canvas.Width, sequence.Canvas.Height, sequence.Canvas.FrameRate);
        int divisor = Math.Clamp(previewDivisor, 1, 8);
        int targetW = Math.Max(2, (baseWidth / divisor) / 2 * 2);
        int targetH = Math.Max(2, (baseHeight / divisor) / 2 * 2);

        if (sceneTarget == null || sceneWidth != targetW || sceneHeight != targetH)
        {
            sceneTarget?.Dispose();
            sceneTarget = new CanvasRenderTarget(device, targetW, targetH, 96f);
            sceneWidth = targetW;
            sceneHeight = targetH;
        }

        double scaleRatio = (double)targetW / baseWidth;
        var (segIndex, segStart) = FindSegmentAt(sequence, position);
        EditSegment? activeSegment = segIndex >= 0 ? sequence.Segments[segIndex] : null;
        var visibleElements = sequence.Elements.Where(item =>
            item.Kind != ElementKind.Audio && item.Start <= position && position < item.End).ToArray();
        bool hasUnderlays = visibleElements.Any(item => item.BehindVideo);

        using (var ds = sceneTarget.CreateDrawingSession())
        {
            ds.Clear(Colors.Black);

            // Underlays
            foreach (var item in visibleElements)
            {
                if (!item.BehindVideo) continue;
                DrawElement(ds, device, item, position, targetW, targetH, scaleRatio, playing,
                    overrideElementId == item.Id ? transformOverride : null,
                    overrideElementId == item.Id ? opacityOverride : null);
            }

            // Main video segment
            if (activeSegment is { VideoRemoved: false } seg)
            {
                var pose = MotionKeyframes.At(seg.Keyframes, position - segStart, MotionPose.From(seg));
                if (overrideElementId == null && transformOverride != null)
                {
                    pose = pose with
                    {
                        X = transformOverride.X, Y = transformOverride.Y,
                        ScaleX = transformOverride.Width, ScaleY = transformOverride.Height,
                        Rotation = transformOverride.Angle, FlipX = transformOverride.FlipX, FlipY = transformOverride.FlipY
                    };
                }
                if (overrideElementId == null && opacityOverride.HasValue)
                    pose = pose with { Opacity = opacityOverride.Value };

                // Main segment full-canvas background paint (matches EditRenderer.Export.cs)
                if (!hasUnderlays && seg.Appearance.Background is { } bgPaint)
                {
                    using var bgBrush = CreatePaintBrush(device, bgPaint, new Rect(0, 0, targetW, targetH));
                    ds.FillRectangle(0, 0, targetW, targetH, bgBrush);
                }

                string key = SlotKey("main", seg.Source.Path);
                var slot = GetOrCreateSlot(key, seg.Source.Path);
                int decodeW = Math.Max(2, seg.Source.Width / divisor);
                int decodeH = Math.Max(2, seg.Source.Height / divisor);
                var bitmap = slot.CopyLatestFrame(device, decodeW, decodeH);
                if (bitmap != null)
                {
                    double fit = Math.Min((double)targetW / seg.Source.Width, (double)targetH / seg.Source.Height);
                    double baseLayerW = seg.Source.Width * fit * pose.Scale;
                    double baseLayerH = seg.Source.Height * fit * pose.Scale;
                    DrawLayerBitmap(ds, device, bitmap, baseLayerW, baseLayerH, targetW, targetH,
                        pose, seg.Effects, seg.VideoEffects, seg.Appearance with { Background = null },
                        isCaption: false);
                }
            }

            // Foreground overlays
            foreach (var item in visibleElements)
            {
                if (item.BehindVideo) continue;
                DrawElement(ds, device, item, position, targetW, targetH, scaleRatio, playing,
                    overrideElementId == item.Id ? transformOverride : null,
                    overrideElementId == item.Id ? opacityOverride : null);
            }
        }

        // Blit composited scene uniformly into viewport
        double viewW = sender.ActualWidth, viewH = sender.ActualHeight;
        if (viewW <= 0 || viewH <= 0) return;
        double aspect = (double)baseWidth / baseHeight;
        double fittedW = Math.Min(viewW, viewH * aspect);
        double fittedH = fittedW / aspect;
        var destRect = new Rect((viewW - fittedW) / 2, (viewH - fittedH) / 2, fittedW, fittedH);
        args.DrawingSession.DrawImage(sceneTarget, destRect, new Rect(0, 0, targetW, targetH), 1f,
            playing ? CanvasImageInterpolation.Linear : CanvasImageInterpolation.HighQualityCubic);
    }

    private void DrawElement(CanvasDrawingSession ds, ICanvasResourceCreator device, EditElement item,
        TimeSpan position, int canvasW, int canvasH, double scaleRatio, bool playing,
        TransformOverride? transformOverride, double? opacityOverride)
    {
        var pose = MotionKeyframes.At(item.Keyframes, position - item.Start, MotionPose.From(item));
        if (transformOverride != null)
        {
            pose = pose with
            {
                X = transformOverride.X, Y = transformOverride.Y,
                Scale = item.Size, ScaleX = transformOverride.Width, ScaleY = transformOverride.Height,
                Rotation = transformOverride.Angle, FlipX = transformOverride.FlipX, FlipY = transformOverride.FlipY
            };
        }
        if (opacityOverride.HasValue) pose = pose with { Opacity = opacityOverride.Value };

        if (item.Kind == ElementKind.Text)
        {
            var capKey = CaptionKey(item);
            if (captionBitmaps.TryGetValue(capKey, out var cap))
            {
                lastCaptionByElement[item.Id] = cap;
                double unit = canvasH * pose.Scale / CaptionAss.FontSize;
                double w = cap.Width * unit;
                double h = cap.Height * unit;
                // Caption bitmap already has Fill/Stroke/Background/Shadow baked in from CaptionPicture
                DrawLayerBitmap(ds, device, cap.Bitmap, w, h, canvasW, canvasH,
                    pose, VideoAdjustment.Default, item.LayerEffects, LayerAppearance.Default with { Opacity = pose.Opacity },
                    isCaption: true);
            }
            else
            {
                EnsureCaptionLoaded(device, item, capKey);
                // Keep the previous rendered caption anchored cleanly in place while style/font re-renders
                // so text never jumps out of its selection box during formatting changes.
                if (lastCaptionByElement.TryGetValue(item.Id, out var previous) &&
                    string.Equals(previous.Text, item.Value, StringComparison.Ordinal))
                {
                    double unit = canvasH * pose.Scale / CaptionAss.FontSize;
                    double w = previous.Width * unit;
                    double h = previous.Height * unit;
                    DrawLayerBitmap(ds, device, previous.Bitmap, w, h, canvasW, canvasH,
                        pose, VideoAdjustment.Default, item.LayerEffects, LayerAppearance.Default with { Opacity = pose.Opacity },
                        isCaption: true);
                }
                else
                {
                    DrawFallbackCaption(ds, device, item, pose, canvasW, canvasH);
                }
            }
            return;
        }

        if (item.Kind == ElementKind.Image)
        {
            if (imageBitmaps.TryGetValue(item.Value, out var bmp))
            {
                double w = canvasW * pose.Scale;
                double h = bmp.SizeInPixels.Width > 0 ? w * bmp.SizeInPixels.Height / bmp.SizeInPixels.Width : w;
                DrawLayerBitmap(ds, device, bmp, w, h, canvasW, canvasH,
                    pose, VideoAdjustment.Default, item.LayerEffects, item.Appearance with { Opacity = pose.Opacity },
                    isCaption: false);
            }
            else
            {
                EnsureImageLoaded(device, item.Value);
            }
            return;
        }

        if (item.Kind == ElementKind.Video && item.VisualMedia is { } media)
        {
            string key = SlotKey(item.Id.ToString("N"), item.Value);
            var slot = GetOrCreateSlot(key, item.Value);
            int decodeW = Math.Max(2, (int)Math.Round(media.Width * Math.Min(1.0, scaleRatio)));
            int decodeH = Math.Max(2, (int)Math.Round(media.Height * Math.Min(1.0, scaleRatio)));
            var bmp = slot.CopyLatestFrame(device, decodeW, decodeH);
            if (bmp != null)
            {
                double w = canvasW * pose.Scale;
                double h = media.Width > 0 ? w * media.Height / media.Width : w;
                DrawLayerBitmap(ds, device, bmp, w, h, canvasW, canvasH,
                    pose, VideoAdjustment.Default, item.LayerEffects, item.Appearance with { Opacity = pose.Opacity },
                    isCaption: false);
            }
        }
    }

    private void DrawLayerBitmap(CanvasDrawingSession ds, ICanvasResourceCreator device, CanvasBitmap source,
        double baseWidth, double baseHeight, int canvasW, int canvasH, MotionPose pose,
        VideoAdjustment legacyColor, IReadOnlyList<ClipEffect> effects, LayerAppearance appearance, bool isCaption)
    {
        if (baseWidth < 0.5 || baseHeight < 0.5 || pose.Opacity <= 0.001) return;

        float srcW = (float)source.Size.Width;
        float srcH = (float)source.Size.Height;
        if (srcW < 1 || srcH < 1) return;

        float layerW = (float)(baseWidth * pose.ScaleX);
        float layerH = (float)(baseHeight * pose.ScaleY);
        if (layerW < 0.5f || layerH < 0.5f) return;

        var disposables = new List<IDisposable>();
        try
        {
            // Scale source bitmap into layer pixel dimensions first so blur/pixelate/rgbSplit radii are consistent
            ICanvasImage current = new ScaleEffect
            {
                Source = source,
                Scale = new Vector2(layerW / srcW, layerH / srcH),
                InterpolationMode = CanvasImageInterpolation.Linear
            };
            disposables.Add(current);

            // Apply legacy color adjustment if non-default
            if (legacyColor.Brightness != 0 || legacyColor.Contrast != 1 || legacyColor.Saturation != 1)
            {
                var eq = CreateColorEqEffect(current, legacyColor.Brightness, legacyColor.Contrast, legacyColor.Saturation);
                disposables.Add(eq);
                current = eq;
            }

            // Apply enabled video effects in stack order
            foreach (var fx in effects)
            {
                if (!fx.Enabled) continue;
                var next = ApplyGpuEffect(device, current, fx, layerW, layerH, canvasH, disposables);
                if (next != null) current = next;
            }

            // Apply horizontal/vertical flip inside the effect graph rather than via negative
            // scale on ds.Transform, avoiding Direct2D's negative-determinant effect clipping bug.
            if (pose.FlipX || pose.FlipY)
            {
                var flip = new Transform2DEffect
                {
                    Source = current,
                    TransformMatrix = Matrix3x2.CreateScale(pose.FlipX ? -1f : 1f, pose.FlipY ? -1f : 1f,
                        new Vector2(layerW / 2f, layerH / 2f))
                };
                disposables.Add(flip);
                current = flip;
            }

            float centerX = (float)((0.5 + pose.X) * canvasW);
            float centerY = (float)((0.5 + pose.Y) * canvasH);
            float rad = (float)(pose.Rotation * Math.PI / 180.0);

            // Rigid positive-determinant transform mapping [0..layerW, 0..layerH] centered at (centerX, centerY)
            var transform =
                Matrix3x2.CreateTranslation(-layerW / 2f, -layerH / 2f) *
                Matrix3x2.CreateRotation(rad) *
                Matrix3x2.CreateTranslation(centerX, centerY);

            var savedTransform = ds.Transform;
            ds.Transform = transform * savedTransform;
            using var opacityLayer = pose.Opacity < 0.999 ? ds.CreateLayer((float)Math.Clamp(pose.Opacity, 0, 1)) : null;

            // Shadow behind layer (supports distance, blur radius, and strength/opacity)
            if (!isCaption && appearance.Shadow is { } shadow)
            {
                double strength = Math.Clamp(appearance.ShadowOpacity, 0, 1);
                if (strength > 0.001)
                {
                    float offset = (float)Math.Max(0, Math.Round(appearance.ShadowDistance * canvasH / 540.0));
                    float blurPx = (float)Math.Max(0, appearance.ShadowBlur * canvasH / 540.0);
                    var shadowRect = new Rect(offset, offset, layerW, layerH);
                    if (blurPx < 0.25f)
                    {
                        using var shadowBrush = CreatePaintBrush(device, shadow, shadowRect, alphaScale: strength);
                        ds.FillRectangle(shadowRect, shadowBrush);
                    }
                    else
                    {
                        using var shadowList = new CanvasCommandList(device);
                        using (var sds = shadowList.CreateDrawingSession())
                        {
                            using var shadowBrush = CreatePaintBrush(device, shadow, shadowRect, alphaScale: strength);
                            sds.FillRectangle(shadowRect, shadowBrush);
                        }
                        using var shadowBlur = new GaussianBlurEffect
                        {
                            Source = shadowList,
                            BlurAmount = Math.Min(blurPx, 100f),
                            BorderMode = EffectBorderMode.Soft,
                            Optimization = EffectOptimization.Speed
                        };
                        ds.DrawImage(shadowBlur);
                    }
                }
            }

            // Stroke border around layer
            if (!isCaption && appearance.Stroke is { } stroke)
            {
                float sw = (float)Math.Max(1, Math.Round(appearance.StrokeWidth * canvasH / 540.0));
                var strokeRect = new Rect(-sw, -sw, layerW + sw * 2, layerH + sw * 2);
                using var strokeBrush = CreatePaintBrush(device, stroke, strokeRect);
                ds.FillRectangle(strokeRect, strokeBrush);
            }

            // Background behind transparent areas
            if (!isCaption && appearance.Background is { } bg)
            {
                var rect = new Rect(0, 0, layerW, layerH);
                using var bgBrush = CreatePaintBrush(device, bg, rect);
                ds.FillRectangle(rect, bgBrush);
            }

            // Draw the effect-processed image
            ds.DrawImage(current);

            // Fill / Tint overlay (0.45 * opacity, matching EditRenderer.Appearance.cs)
            if (!isCaption && appearance.Fill is { } fill)
            {
                var rect = new Rect(0, 0, layerW, layerH);
                using var fillBrush = CreatePaintBrush(device, fill, rect, alphaScale: 0.45);
                ds.FillRectangle(rect, fillBrush);
            }

            ds.Transform = savedTransform;
        }
        finally
        {
            for (int i = disposables.Count - 1; i >= 0; i--)
                disposables[i].Dispose();
        }
    }

    private ICanvasImage? ApplyGpuEffect(ICanvasResourceCreator device, ICanvasImage input, ClipEffect fx,
        float layerW, float layerH, int canvasH, List<IDisposable> disposables)
    {
        float scale = canvasH / 1080f;
        switch (fx.Kind)
        {
            case ClipEffectKind.Color:
                if (fx.Amount == 0 && fx.Contrast == 1 && fx.Saturation == 1) return null;
                var colorFx = CreateColorEqEffect(input, fx.Amount, fx.Contrast, fx.Saturation);
                disposables.Add(colorFx);
                return colorFx;

            case ClipEffectKind.Monochrome:
                var mono = new SaturationEffect { Source = input, Saturation = (float)Math.Clamp(1 - fx.Amount, 0, 1) };
                disposables.Add(mono);
                return mono;

            case ClipEffectKind.Blur when fx.Amount > 0:
                var blur = new GaussianBlurEffect
                {
                    Source = input,
                    BlurAmount = (float)Math.Clamp(fx.Amount * scale, 0, 100),
                    BorderMode = fx.ExpandBounds ? EffectBorderMode.Soft : EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Speed
                };
                disposables.Add(blur);
                if (!fx.ExpandBounds)
                {
                    var crop = new CropEffect { Source = blur, SourceRectangle = new Rect(0, 0, layerW, layerH) };
                    disposables.Add(crop);
                    return crop;
                }
                return blur;

            case ClipEffectKind.Mirror:
                var mirror = new Transform2DEffect
                {
                    Source = input,
                    TransformMatrix = Matrix3x2.CreateScale(-1, 1, new Vector2(layerW / 2f, layerH / 2f))
                };
                disposables.Add(mirror);
                return mirror;

            case ClipEffectKind.Invert:
                var inv = new InvertEffect { Source = input };
                disposables.Add(inv);
                return inv;

            case ClipEffectKind.Sepia when fx.Amount > 0:
                // Linear blend from identity to standard sepia matrix, matching FFmpeg colorchannelmixer exactly.
                float sa = (float)Math.Clamp(fx.Amount, 0, 1);
                var sepia = new ColorMatrixEffect
                {
                    Source = input,
                    ClampOutput = true,
                    ColorMatrix = new Matrix5x4
                    {
                        M11 = 1f - sa + 0.393f * sa, M12 = 0.349f * sa,             M13 = 0.272f * sa,             M14 = 0,
                        M21 = 0.769f * sa,           M22 = 1f - sa + 0.686f * sa,   M23 = 0.534f * sa,             M24 = 0,
                        M31 = 0.189f * sa,           M32 = 0.168f * sa,             M33 = 1f - sa + 0.131f * sa,   M34 = 0,
                        M41 = 0,                     M42 = 0,                       M43 = 0,                       M44 = 1,
                        M51 = 0,                     M52 = 0,                       M53 = 0,                       M54 = 0
                    }
                };
                disposables.Add(sepia);
                return sepia;

            case ClipEffectKind.Sharpen when fx.Amount > 0:
                var sharpen = new SharpenEffect { Source = input, Amount = (float)Math.Clamp(fx.Amount * 2, 0, 10) };
                disposables.Add(sharpen);
                return sharpen;

            case ClipEffectKind.Vignette when fx.Amount > 0:
                var vignette = new VignetteEffect
                {
                    Source = input,
                    Amount = (float)Math.Clamp(fx.Amount, 0, 1),
                    Curve = 0.5f,
                    Color = Colors.Black
                };
                disposables.Add(vignette);
                return vignette;

            case ClipEffectKind.Pixelate when fx.Amount >= 2:
                float block = Math.Max(2f, (float)(fx.Amount * scale));
                float downX = Math.Max(1f / layerW, 1f / block);
                float downY = Math.Max(1f / layerH, 1f / block);
                var down = new ScaleEffect
                {
                    Source = input,
                    Scale = new Vector2(downX, downY),
                    InterpolationMode = CanvasImageInterpolation.Linear
                };
                var up = new ScaleEffect
                {
                    Source = down,
                    Scale = new Vector2(1f / downX, 1f / downY),
                    InterpolationMode = CanvasImageInterpolation.NearestNeighbor
                };
                var clip = new CropEffect { Source = up, SourceRectangle = new Rect(0, 0, layerW, layerH) };
                disposables.Add(down);
                disposables.Add(up);
                disposables.Add(clip);
                return clip;

            case ClipEffectKind.RgbSplit when fx.Amount > 0:
                float shift = (float)(fx.Amount * scale);
                var rOnly = new ColorMatrixEffect { Source = input, AlphaMode = CanvasAlphaMode.Straight, ColorMatrix = new Matrix5x4 { M11 = 1 } };
                var rShift = new Transform2DEffect { Source = rOnly, TransformMatrix = Matrix3x2.CreateTranslation(shift, 0) };
                var gOnly = new ColorMatrixEffect { Source = input, AlphaMode = CanvasAlphaMode.Straight, ColorMatrix = new Matrix5x4 { M22 = 1, M44 = 1 } };
                var bOnly = new ColorMatrixEffect { Source = input, AlphaMode = CanvasAlphaMode.Straight, ColorMatrix = new Matrix5x4 { M33 = 1 } };
                var bShift = new Transform2DEffect { Source = bOnly, TransformMatrix = Matrix3x2.CreateTranslation(-shift, 0) };
                var comp = new CompositeEffect { Mode = CanvasComposite.Add };
                comp.Sources.Add(rShift);
                comp.Sources.Add(gOnly);
                comp.Sources.Add(bShift);
                var cropRgb = new CropEffect { Source = comp, SourceRectangle = new Rect(0, 0, layerW, layerH) };
                disposables.Add(rOnly);
                disposables.Add(rShift);
                disposables.Add(gOnly);
                disposables.Add(bOnly);
                disposables.Add(bShift);
                disposables.Add(comp);
                disposables.Add(cropRgb);
                return cropRgb;

            case ClipEffectKind.Fisheye when fx.Amount != 0:
                // Use a full 2.0x expanded domain when Extend beyond edges is enabled so +100%
                // barrel magnification fits cleanly to the outer corners without clipping.
                float effW = fx.ExpandBounds ? layerW * 2.0f : layerW;
                float effH = fx.ExpandBounds ? layerH * 2.0f : layerH;
                float padX = (effW - layerW) / 2f;
                float padY = (effH - layerH) / 2f;
                var map = EnsureFisheyeMap(device, effW / Math.Max(1f, effH));
                var scaledMap = new Transform2DEffect
                {
                    Source = map,
                    BorderMode = EffectBorderMode.Hard,
                    TransformMatrix =
                        Matrix3x2.CreateScale(effW / (float)map.Size.Width, effH / (float)map.Size.Height) *
                        Matrix3x2.CreateTranslation(-padX, -padY),
                    InterpolationMode = CanvasImageInterpolation.Linear
                };
                var disp = new DisplacementMapEffect
                {
                    Source = input,
                    Displacement = scaledMap,
                    XChannelSelect = EffectChannelSelect.Red,
                    YChannelSelect = EffectChannelSelect.Green,
                    Amount = (float)(fx.Amount * Math.Max(effW, effH) / 1.8)
                };
                // Crop strictly to the displacement map domain so transparent pixels outside the map
                // (where R=G=0 -> offset -0.5*Amount) never generate a shifted ghost copy.
                var cropFish = new CropEffect
                {
                    Source = disp,
                    SourceRectangle = new Rect(-padX, -padY, effW, effH)
                };
                disposables.Add(scaledMap);
                disposables.Add(disp);
                disposables.Add(cropFish);
                return cropFish;

            default:
                return null;
        }
    }

    private static ColorMatrixEffect CreateColorEqEffect(ICanvasImage source, double brightness, double contrast, double saturation)
    {
        float c = (float)contrast;
        float s = (float)saturation;
        float invS = 1f - s;
        const float rw = 0.2126f, gw = 0.7152f, bw = 0.0722f;
        float offset = 0.5f * (1f - c) + (float)brightness;

        return new ColorMatrixEffect
        {
            Source = source,
            ClampOutput = true,
            ColorMatrix = new Matrix5x4
            {
                M11 = c * (rw * invS + s), M12 = c * (rw * invS), M13 = c * (rw * invS), M14 = 0,
                M21 = c * (gw * invS), M22 = c * (gw * invS + s), M23 = c * (gw * invS), M24 = 0,
                M31 = c * (bw * invS), M32 = c * (bw * invS), M33 = c * (bw * invS + s), M34 = 0,
                M41 = 0, M42 = 0, M43 = 0, M44 = 1,
                M51 = offset, M52 = offset, M53 = offset, M54 = 0
            }
        };
    }

    private CanvasBitmap EnsureFisheyeMap(ICanvasResourceCreator device, float aspect)
    {
        int bucket = Math.Clamp((int)Math.Round(aspect * 100f), 10, 1000);
        if (fisheyeMaps.TryGetValue(bucket, out var existing)) return existing;
        if (fisheyeMaps.Count >= 6)
        {
            var oldest = fisheyeMaps.Keys.First();
            fisheyeMaps[oldest].Dispose();
            fisheyeMaps.Remove(oldest);
        }
        const int size = 128;
        double a = bucket / 100.0;
        double halfW = a >= 1.0 ? 1.0 : a;
        double halfH = a >= 1.0 ? 1.0 / a : 1.0;
        double r2Max = halfW * halfW + halfH * halfH;
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            double offY = ((y / (double)(size - 1)) * 2.0 - 1.0) * halfH;
            for (int x = 0; x < size; x++)
            {
                double offX = ((x / (double)(size - 1)) * 2.0 - 1.0) * halfW;
                double r2 = (offX * offX + offY * offY) / r2Max;
                // Matches FFmpeg lenscorrection=k1=-0.65*amount:k2=0.15*amount with 1.8x encoding gain
                double k = (-0.65 * r2 + 0.15 * r2 * r2) * 0.9;
                double dx = Math.Clamp(0.5 + offX * k, 0, 1);
                double dy = Math.Clamp(0.5 + offY * k, 0, 1);
                int idx = (y * size + x) * 4;
                pixels[idx] = (byte)Math.Round(dx * 255);     // R -> X displacement
                pixels[idx + 1] = (byte)Math.Round(dy * 255); // G -> Y displacement
                pixels[idx + 2] = 128;
                pixels[idx + 3] = 255;
            }
        }
        return fisheyeMaps[bucket] = CanvasBitmap.CreateFromBytes(device, pixels, size, size, DirectXPixelFormat.R8G8B8A8UIntNormalized);
    }

    private static ICanvasBrush CreatePaintBrush(ICanvasResourceCreator device, LayerPaint paint, Rect bounds, double alphaScale = 1.0)
    {
        if (!paint.IsGradient)
        {
            return new CanvasSolidColorBrush(device, ColorOf(paint.Color, paint.Opacity * alphaScale));
        }
        var (dx, dy) = paint.Direction();
        double span = (Math.Abs(dx) + Math.Abs(dy)) / 2.0;
        var stops = paint.Points().Select(stop => new CanvasGradientStop
        {
            Position = (float)stop.Position,
            Color = ColorOf(stop.Color, stop.Opacity * alphaScale)
        }).ToArray();
        return new CanvasLinearGradientBrush(device, stops)
        {
            StartPoint = new Vector2((float)(bounds.X + (0.5 - dx * span) * bounds.Width),
                (float)(bounds.Y + (0.5 - dy * span) * bounds.Height)),
            EndPoint = new Vector2((float)(bounds.X + (0.5 + dx * span) * bounds.Width),
                (float)(bounds.Y + (0.5 + dy * span) * bounds.Height))
        };
    }

    private static Color ColorOf(uint rgb, double opacity) =>
        Color.FromArgb((byte)Math.Clamp(Math.Round(opacity * 255), 0, 255), (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static void DrawFallbackCaption(CanvasDrawingSession ds, ICanvasResourceCreator device,
        EditElement item, MotionPose pose, int canvasW, int canvasH)
    {
        var style = item.TextStyle ?? CaptionStyle.Default;
        float fontSize = Math.Max(4f, (float)(canvasH * pose.Scale * 0.78));
        using var format = new CanvasTextFormat
        {
            FontFamily = style.Family,
            FontSize = fontSize,
            FontWeight = style.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
            FontStyle = style.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            HorizontalAlignment = style.Alignment switch
            {
                CaptionAlignment.Left => CanvasHorizontalAlignment.Left,
                CaptionAlignment.Right => CanvasHorizontalAlignment.Right,
                _ => CanvasHorizontalAlignment.Center
            },
            WordWrapping = CanvasWordWrapping.NoWrap,
            LineSpacing = fontSize * (float)(style.LineSpacing / 100.0)
        };
        string text = style.FormatText(item.Value);
        using var layout = new CanvasTextLayout(device, text, format, float.PositiveInfinity, float.PositiveInfinity);
        var bounds = layout.DrawBounds;
        if (bounds.Width < 0.5 || bounds.Height < 0.5) bounds = layout.LayoutBounds;
        float centerX = (float)((0.5 + pose.X) * canvasW);
        float centerY = (float)((0.5 + pose.Y) * canvasH);
        float rad = (float)(pose.Rotation * Math.PI / 180.0);

        var saved = ds.Transform;
        ds.Transform =
            Matrix3x2.CreateTranslation(-(float)(bounds.X + bounds.Width / 2), -(float)(bounds.Y + bounds.Height / 2)) *
            Matrix3x2.CreateScale((float)(pose.ScaleX * (pose.FlipX ? -1 : 1)), (float)(pose.ScaleY * (pose.FlipY ? -1 : 1))) *
            Matrix3x2.CreateRotation(rad) *
            Matrix3x2.CreateTranslation(centerX, centerY) *
            saved;
        using var opacityLayer = pose.Opacity < 0.999 ? ds.CreateLayer((float)Math.Clamp(pose.Opacity, 0, 1)) : null;
        if (!item.Appearance.HideCaptionFill)
        {
            var fill = item.Appearance.Fill ?? new LayerPaint(style.Rgb);
            using var brush = CreatePaintBrush(device, fill, bounds);
            ds.DrawTextLayout(layout, 0, 0, brush);
        }
        ds.Transform = saved;
    }

    private void EnsureImageLoaded(ICanvasResourceCreator device, string path)
    {
        if (disposed || !loadingImages.Add(path)) return;
        _ = LoadImageAsync(device, path);
    }

    private async Task LoadImageAsync(ICanvasResourceCreator device, string path)
    {
        try
        {
            CanvasBitmap bitmap;
            try
            {
                bitmap = await CanvasBitmap.LoadAsync(device, path);
            }
            catch
            {
                var pngBytes = await renderer.OverlayImageAsync(path, 1536, lifetime.Token).ConfigureAwait(false);
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(pngBytes.AsBuffer());
                stream.Seek(0);
                bitmap = await CanvasBitmap.LoadAsync(device, stream);
            }
            if (disposed) { bitmap.Dispose(); return; }
            dispatcher.TryEnqueue(() =>
            {
                if (disposed) { bitmap.Dispose(); return; }
                if (imageBitmaps.Count >= 24)
                {
                    var oldestKey = imageBitmaps.Keys.First();
                    imageBitmaps[oldestKey].Dispose();
                    imageBitmaps.Remove(oldestKey);
                }
                if (imageBitmaps.TryGetValue(path, out var prev)) prev.Dispose();
                imageBitmaps[path] = bitmap;
                loadingImages.Remove(path);
                requestInvalidate();
                onAssetBoundsUpdated?.Invoke();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("EditorGpuCompositor.LoadImage", ex);
            dispatcher.TryEnqueue(() => loadingImages.Remove(path));
        }
    }

    private void EnsureCaptionLoaded(ICanvasResourceCreator device, EditElement item, (string, CaptionStyle, LayerAppearance) key)
    {
        if (disposed || !loadingCaptions.Add(key)) return;
        _ = LoadCaptionAsync(device, item, key);
    }

    private async Task LoadCaptionAsync(ICanvasResourceCreator device, EditElement item, (string, CaptionStyle, LayerAppearance) key)
    {
        try
        {
            var picture = await renderer.CaptionPictureAsync(item, lifetime.Token).ConfigureAwait(false);
            if (disposed) return;
            var bgra = await Task.Run(() => PremultiplyBgra(picture.Rgba), lifetime.Token).ConfigureAwait(false);
            if (disposed) return;
            dispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (disposed) return;
                    var bmp = CanvasBitmap.CreateFromBytes(device, bgra, picture.Width, picture.Height,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized);
                    if (captionBitmaps.Count >= 16)
                    {
                        var oldestKey = captionBitmaps.Keys.First();
                        var evicted = captionBitmaps[oldestKey];
                        captionBitmaps.Remove(oldestKey);
                        // Don't dispose if still pinned as the latest fallback for an active element
                        if (!lastCaptionByElement.Values.Contains(evicted))
                            evicted.Bitmap.Dispose();
                    }
                    if (captionBitmaps.TryGetValue(key, out var prev) && !lastCaptionByElement.Values.Contains(prev))
                        prev.Bitmap.Dispose();
                    var entry = new CaptionGpuEntry(bmp, picture.Width, picture.Height, item.Value);
                    captionBitmaps[key] = entry;
                    if (lastCaptionByElement.TryGetValue(item.Id, out var prevElem) &&
                        !captionBitmaps.Values.Contains(prevElem) && !ReferenceEquals(prevElem, entry))
                        prevElem.Bitmap.Dispose();
                    lastCaptionByElement[item.Id] = entry;
                    requestInvalidate();
                    onAssetBoundsUpdated?.Invoke();
                }
                catch (Exception ex) { Log.Error("EditorGpuCompositor.UploadCaption", ex); }
                finally { loadingCaptions.Remove(key); }
            });
        }
        catch (OperationCanceledException) { dispatcher.TryEnqueue(() => loadingCaptions.Remove(key)); }
        catch (Exception ex)
        {
            Log.Error("EditorGpuCompositor.LoadCaption", ex);
            dispatcher.TryEnqueue(() => loadingCaptions.Remove(key));
        }
    }

    private void RequestFallbackFrame(VideoSlot slot, SourceMedia source, TimeSpan sourceTime)
    {
        if (disposed || (sourceTime - slot.FallbackTime).Duration() < TimeSpan.FromMilliseconds(40)) return;
        slot.FallbackTime = sourceTime;
        try { slot.FallbackCts?.Cancel(); slot.FallbackCts?.Dispose(); } catch { }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        slot.FallbackCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                var bytes = await renderer.FrameAsync(source, sourceTime, Math.Min(1280, source.Width),
                    Math.Min(720, source.Height), cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || disposed) return;
                dispatcher.TryEnqueue(async () =>
                {
                    if (cts.IsCancellationRequested || disposed || sceneTarget == null) return;
                    try
                    {
                        using var stream = new InMemoryRandomAccessStream();
                        await stream.WriteAsync(bytes.AsBuffer());
                        stream.Seek(0);
                        var bmp = await CanvasBitmap.LoadAsync(sceneTarget.Device, stream);
                        if (disposed) { bmp.Dispose(); return; }
                        slot.FallbackFrame?.Dispose();
                        slot.FallbackFrame = bmp;
                        requestInvalidate();
                    }
                    catch { }
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }, cts.Token);
    }

    private VideoSlot GetOrCreateSlot(string key, string path)
    {
        if (videoSlots.TryGetValue(key, out var existing))
        {
            existing.LastUsedTick = Environment.TickCount64;
            return existing;
        }
        var slot = new VideoSlot(path, NotifyFrameReady);
        videoSlots[key] = slot;
        return slot;
    }

    private static string SlotKey(string slot, string path) => $"{slot}|{path}";

    private static (string, CaptionStyle, LayerAppearance) CaptionKey(EditElement item) =>
        (item.Value, item.TextStyle ?? CaptionStyle.Default, item.Appearance with { Opacity = 1 });

    private static (int Index, TimeSpan Start) FindSegmentAt(EditSequence sequence, TimeSpan position)
    {
        var offset = TimeSpan.Zero;
        for (int i = 0; i < sequence.Segments.Length; i++)
        {
            var dur = sequence.Segments[i].Duration;
            if (position < offset + dur) return (i, offset);
            offset += dur;
        }
        if (sequence.Segments.Length > 0 && position == offset && position == sequence.Duration)
            return (sequence.Segments.Length - 1, offset - sequence.Segments[^1].Duration);
        return (-1, TimeSpan.Zero);
    }

    private static byte[] PremultiplyBgra(byte[] rgba)
    {
        var result = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            result[i] = (byte)(rgba[i + 2] * alpha / 255);
            result[i + 1] = (byte)(rgba[i + 1] * alpha / 255);
            result[i + 2] = (byte)(rgba[i] * alpha / 255);
            result[i + 3] = (byte)alpha;
        }
        return result;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { lifetime.Cancel(); } catch { }
        foreach (var slot in videoSlots.Values) slot.Dispose();
        videoSlots.Clear();
        ResetGpuResources();
    }
}
