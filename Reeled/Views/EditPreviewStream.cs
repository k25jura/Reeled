using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Reeled.Models.Editing;
using Reeled.Services.Editing;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace Reeled.Views;

/// <summary>Supplies timestamped samples from cached windows to a single Windows playback session.</summary>
internal sealed class EditPreviewStream : IDisposable
{
    private readonly EditPreviewCache cache;
    private readonly CancellationTokenSource cancellation = new();
    private readonly CancellationToken token;
    private readonly MediaStreamSource stream;
    private readonly int divisor;
    private readonly TimeSpan duration;
    private readonly object gate = new();
    private readonly Dictionary<TimeSpan, (Task<PreviewSamples> Task, bool Speculative)> windows = new();
    private TimeSpan warmStart = TimeSpan.MinValue;
    private TimeSpan initialPosition;
    private bool started;
    private bool stopped;
    private bool disposed;
    private Cursor video = new(), audio = new();

    private sealed class Cursor
    {
        public TimeSpan Position;
        public bool First = true;
    }

    public EditSequence Sequence { get; }
    public int Divisor => divisor;
    public TimeSpan InitialWindow => PreviewWindow.StartAt(duration, initialPosition);
    public MediaSource Source { get; }

    public EditPreviewStream(EditPreviewCache cache, EditSequence sequence, int divisor, TimeSpan initialPosition)
    {
        this.cache = cache;
        this.divisor = divisor;
        this.initialPosition = initialPosition;
        token = cancellation.Token;
        Sequence = sequence;
        duration = sequence.Duration;

        var options = EditRenderer.PreviewOptions(sequence, divisor);
        var picture = VideoEncodingProperties.CreateH264();
        picture.Width = (uint)options.Width;
        picture.Height = (uint)options.Height;
        picture.FrameRate.Numerator = (uint)Math.Round(options.FrameRate * 1000);
        picture.FrameRate.Denominator = 1000;
        picture.PixelAspectRatio.Numerator = picture.PixelAspectRatio.Denominator = 1;
        var sound = AudioEncodingProperties.CreatePcm(PreviewSamples.AudioRate, PreviewSamples.AudioChannels, 16);
        stream = new MediaStreamSource(new VideoStreamDescriptor(picture), new AudioStreamDescriptor(sound))
        {
            Duration = duration,
            CanSeek = true,
            BufferTime = TimeSpan.FromMilliseconds(400)
        };
        stream.Starting += OnStarting;
        stream.SampleRequested += OnSampleRequested;
        Source = MediaSource.CreateFromMediaStreamSource(stream);
    }

    public bool IsReadyAt(TimeSpan position)
    {
        lock (gate)
            return windows.TryGetValue(PreviewWindow.StartAt(duration, position), out var entry) && entry.Task.IsCompletedSuccessfully;
    }

    public Task PrepareAsync(TimeSpan position) => GetWindow(PreviewWindow.StartAt(duration, position));

    public void SetInitialPosition(TimeSpan position) => initialPosition = position;

    public void Warm(TimeSpan position)
    {
        var start = PreviewWindow.StartAt(duration, position);
        lock (gate)
        {
            if (token.IsCancellationRequested || warmStart == start) return;
            warmStart = start;
            foreach (var time in windows.Keys.Where(time => time < start - PreviewWindow.Length ||
                time > start + PreviewWindow.Length * 2).ToArray()) windows.Remove(time);
        }
        _ = WarmAsync(start);
    }

    private async Task WarmAsync(TimeSpan start)
    {
        try
        {
            for (var time = start; time < duration && time <= start + PreviewWindow.Length * 2;
                time = PreviewWindow.EndAt(duration, time))
            {
                lock (gate) if (warmStart != start) return;
                await GetWindow(time, speculative: time != start).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Demand retries a failed speculative render. */ }
    }

    private Task<PreviewSamples> GetWindow(TimeSpan start, bool speculative = false)
    {
        lock (gate)
        {
            if (windows.TryGetValue(start, out var existing) && !existing.Task.IsFaulted && !existing.Task.IsCanceled &&
                (existing.Task.IsCompletedSuccessfully || speculative || !existing.Speculative))
                return existing.Task;
            var task = Task.Run(async () =>
            {
                var (_, slice) = PreviewWindow.At(Sequence, start);
                var plan = EditPreviewCache.Describe(slice, divisor);
                return await cache.LoadAsync(plan, token, speculative).ConfigureAwait(false);
            }, token);
            windows[start] = (task, speculative);
            return task;
        }
    }

    private void OnStarting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args)
    {
        TimeSpan position;
        lock (gate)
        {
            if (stopped || token.IsCancellationRequested) return;
            if (started && args.Request.StartPosition == null) return;
            position = args.Request.StartPosition.GetValueOrDefault(initialPosition);
            if (!started && position == TimeSpan.Zero) position = initialPosition;
            started = true;
            video = new Cursor { Position = position };
            audio = new Cursor { Position = position };
        }
        try { args.Request.SetActualStartPosition(position); }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }
        Warm(position);
    }

    private async void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        MediaStreamSourceSampleRequest request;
        MediaStreamSourceSampleRequestDeferral deferral;
        try
        {
            request = args.Request;
            deferral = request.GetDeferral();
        }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }

        try
        {
            bool isVideo = request.StreamDescriptor is VideoStreamDescriptor;
            Cursor cursor;
            TimeSpan position;
            lock (gate)
            {
                if (stopped || token.IsCancellationRequested) return;
                cursor = isVideo ? video : audio;
                position = cursor.Position;
            }
            if (position >= duration || token.IsCancellationRequested) return;
            var start = PreviewWindow.StartAt(duration, position);
            var end = PreviewWindow.EndAt(duration, start);
            var block = await GetWindow(start).ConfigureAwait(false);
            lock (gate)
            {
                if (stopped || token.IsCancellationRequested || !ReferenceEquals(cursor, isVideo ? video : audio)) return;
                var sample = isVideo ? VideoSample(block, start, end, position) : AudioSample(block, start, end, position);
                sample.Discontinuous = cursor.First;
                cursor.First = false;
                cursor.Position += sample.Duration;
                request.Sample = sample;
            }
        }
        catch (Exception) when (stopped || token.IsCancellationRequested) { }
        catch (COMException) when (stopped || disposed) { }
        catch (ObjectDisposedException) when (stopped || disposed) { }
        catch (Exception ex)
        {
            Helpers.Log.Error("Streaming editor preview", ex);
            try { sender.NotifyError(MediaStreamSourceErrorStatus.FailedToOpenFile); }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
        }
        finally
        {
            try { deferral.Complete(); }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
        }
    }

    private static MediaStreamSample VideoSample(PreviewSamples block, TimeSpan start, TimeSpan end, TimeSpan position)
    {
        long span = Math.Max(1, (end - start).Ticks);
        int count = block.Frames.Length;
        long relative = Math.Max(0, (position - start).Ticks);
        int index = Math.Clamp((int)(((relative + 1) * count - 1) / span), 0, count - 1);
        var (offset, length) = block.Frames[index];
        long next = span * (index + 1) / count;
        var sample = MediaStreamSample.CreateFromBuffer(block.Video.AsBuffer(offset, length), position);
        sample.KeyFrame = true;
        sample.Duration = TimeSpan.FromTicks(Math.Max(1, next - relative));
        return sample;
    }

    private static MediaStreamSample AudioSample(PreviewSamples block, TimeSpan start, TimeSpan end, TimeSpan position)
    {
        int total = block.Audio.Length / PreviewSamples.BytesPerAudioFrame;
        int index = Math.Clamp((int)Math.Round((position - start).TotalSeconds * PreviewSamples.AudioRate), 0, total - 1);
        int next = Math.Min(total, index + 1024);
        var nextTime = next == total ? end : start + TimeSpan.FromSeconds((double)next / PreviewSamples.AudioRate);
        var sample = MediaStreamSample.CreateFromBuffer(block.Audio.AsBuffer(index * PreviewSamples.BytesPerAudioFrame,
            (next - index) * PreviewSamples.BytesPerAudioFrame), position);
        sample.Duration = TimeSpan.FromTicks(Math.Max(1, (nextTime - position).Ticks));
        return sample;
    }

    public void StopBuffering()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            windows.Clear();
        }
        try
        {
            stream.Starting -= OnStarting;
            stream.SampleRequested -= OnSampleRequested;
        }
        catch (COMException) { }
        catch (ObjectDisposedException) { }
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        StopBuffering();
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        try { Source.Dispose(); }
        catch (COMException) { }
        catch (ObjectDisposedException) { }
    }
}
