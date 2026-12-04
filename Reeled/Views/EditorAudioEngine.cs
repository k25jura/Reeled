using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Reeled.Helpers;
using Reeled.Models.Editing;
using Reeled.Services.Editing;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.MediaProperties;
using Windows.Media.Render;
using WinRT;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Views;

/// <summary>
/// Real-time audio preview engine for the Clip Editor.
/// Streams mixed 48 kHz stereo float32 blocks via Windows AudioGraph with a RAM LRU cache,
/// completely decoupled from video effects and never touching MediaPlayerElement / RTMediaFrame.
/// </summary>
internal sealed class EditorAudioEngine : IDisposable
{
    private const int SampleRate = EditRenderer.PreviewAudioRate;
    private const int Channels = EditRenderer.PreviewAudioChannels;
    private const int MaxCachedBlocks = 16;
    private static readonly TimeSpan BlockLength = TimeSpan.FromSeconds(10);

    [ComImport]
    [Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* buffer, out uint capacity);
    }

    private readonly EditRenderer renderer;
    private readonly object gate = new();
    private readonly SemaphoreSlim renderGate = new(1);
    private readonly Dictionary<string, float[]> blockCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> lru = new();
    private readonly Dictionary<string, Task<float[]>> inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<long, (string Key, EditSequence Slice)> sequenceBlockIndex = new();
    private readonly HashSet<long> queuedWarmStarts = new();

    private AudioGraph? graph;
    private AudioDeviceOutputNode? outputNode;
    private AudioFrameInputNode? inputNode;
    private Task? initTask;
    private bool graphFailed;

    private EditSequence sequence = new([]);
    private TimeSpan duration;
    private long currentSampleFrame;
    private bool playing;
    private bool disposed;

    // Master monotonic clock so playback advances smoothly even if AudioGraph is unavailable or silent
    private long playAnchorTimestamp;
    private TimeSpan playAnchorPosition;
    private int playGeneration;

    private CancellationTokenSource? activeCts;
    private CancellationTokenSource? speculativeCts;
    private int demandWaiters;

    public event Action? PlaybackEnded;

    public bool IsPlaying { get { lock (gate) return playing; } }

    public TimeSpan Position
    {
        get
        {
            lock (gate)
            {
                if (!playing) return playAnchorPosition;
                if (graph != null && !graphFailed && inputNode != null)
                {
                    var sampleTime = TimeSpan.FromSeconds((double)Interlocked.Read(ref currentSampleFrame) / SampleRate);
                    return sampleTime > duration ? duration : sampleTime;
                }
                double elapsed = (Stopwatch.GetTimestamp() - playAnchorTimestamp) / (double)Stopwatch.Frequency;
                var clock = playAnchorPosition + TimeSpan.FromSeconds(Math.Max(0, elapsed));
                return clock > duration ? duration : clock;
            }
        }
    }

    public EditorAudioEngine(EditRenderer renderer)
    {
        this.renderer = renderer;
    }

    public void SetSequence(EditSequence next)
    {
        lock (gate)
        {
            if (!ReferenceEquals(sequence, next))
            {
                sequence = next;
                duration = next.Duration;
                sequenceBlockIndex.Clear();
                queuedWarmStarts.Clear();
            }
            if (playAnchorPosition > duration)
            {
                playAnchorPosition = duration;
                Interlocked.Exchange(ref currentSampleFrame, (long)Math.Round(duration.TotalSeconds * SampleRate));
            }
        }
        WarmAround(Position);
    }

    private (string Key, EditSequence Slice) GetBlockInfo(EditSequence seq, TimeSpan blockStart, TimeSpan blockEnd)
    {
        long id = blockStart.Ticks;
        lock (gate)
        {
            if (ReferenceEquals(sequence, seq) && sequenceBlockIndex.TryGetValue(id, out var cached))
                return cached;
        }
        var slice = SliceForAudio(seq, blockStart, blockEnd);
        string key = AudioSignature(slice);
        lock (gate)
        {
            if (ReferenceEquals(sequence, seq)) sequenceBlockIndex[id] = (key, slice);
        }
        return (key, slice);
    }

    public void Seek(TimeSpan position)
    {
        TimeSpan clamped;
        lock (gate)
        {
            clamped = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, Math.Max(0, duration.Ticks)));
            playAnchorPosition = clamped;
            playAnchorTimestamp = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref currentSampleFrame, (long)Math.Round(clamped.TotalSeconds * SampleRate));
        }
        try { inputNode?.DiscardQueuedFrames(); } catch { }
        WarmAround(clamped);
    }

    public async Task PlayAsync(TimeSpan position)
    {
        if (disposed) return;

        int gen;
        TimeSpan clamped;
        lock (gate)
        {
            if (duration <= TimeSpan.Zero) return;
            gen = ++playGeneration;
            clamped = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, duration.Ticks));
            if (clamped >= duration) clamped = TimeSpan.Zero;
            playAnchorPosition = clamped;
            playAnchorTimestamp = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref currentSampleFrame, (long)Math.Round(clamped.TotalSeconds * SampleRate));
            playing = true;
        }

        // Kick off immediate demand load for current audio block + warm ahead
        WarmAround(clamped);

        await EnsureGraphAsync().ConfigureAwait(false);
        if (disposed) return;

        lock (gate)
        {
            if (!playing || playGeneration != gen || disposed) return;
            // Re-sync sample cursor in case Stopwatch advanced while AudioGraph was initializing
            double elapsed = (Stopwatch.GetTimestamp() - playAnchorTimestamp) / (double)Stopwatch.Frequency;
            var now = playAnchorPosition + TimeSpan.FromSeconds(Math.Max(0, elapsed));
            if (now >= duration)
            {
                playing = false;
                playAnchorPosition = duration;
                Interlocked.Exchange(ref currentSampleFrame, (long)Math.Round(duration.TotalSeconds * SampleRate));
                _ = Task.Run(() => PlaybackEnded?.Invoke());
                return;
            }
            playAnchorPosition = now;
            playAnchorTimestamp = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref currentSampleFrame, (long)Math.Round(now.TotalSeconds * SampleRate));
        }

        try
        {
            inputNode?.DiscardQueuedFrames();
            inputNode?.Start();
            graph?.Start();
        }
        catch (Exception ex)
        {
            Log.Error("EditorAudioEngine.Play", ex);
        }
    }

    public void Pause()
    {
        lock (gate)
        {
            playGeneration++;
            if (!playing) return;
            playAnchorPosition = Position;
            playing = false;
        }
        try
        {
            inputNode?.Stop();
            inputNode?.DiscardQueuedFrames();
            graph?.Stop();
        }
        catch { }
    }

    private Task EnsureGraphAsync()
    {
        lock (gate)
        {
            if (disposed || graph != null || graphFailed) return Task.CompletedTask;
            return initTask ??= InitializeGraphCoreAsync();
        }
    }

    private async Task InitializeGraphCoreAsync()
    {
        try
        {
            var settings = new AudioGraphSettings(AudioRenderCategory.Media)
            {
                QuantumSizeSelectionMode = QuantumSizeSelectionMode.SystemDefault,
                EncodingProperties = AudioEncodingProperties.CreatePcm(SampleRate, Channels, 32)
            };
            settings.EncodingProperties.Subtype = MediaEncodingSubtypes.Float;

            var createResult = await AudioGraph.CreateAsync(settings);
            if (createResult.Status != AudioGraphCreationStatus.Success || disposed)
            {
                graphFailed = true;
                createResult.Graph?.Dispose();
                return;
            }

            var newGraph = createResult.Graph;
            var outResult = await newGraph.CreateDeviceOutputNodeAsync();
            if (outResult.Status != AudioDeviceNodeCreationStatus.Success || disposed)
            {
                graphFailed = true;
                newGraph.Dispose();
                return;
            }

            var inputProps = AudioEncodingProperties.CreatePcm(SampleRate, Channels, 32);
            inputProps.Subtype = MediaEncodingSubtypes.Float;
            var newInput = newGraph.CreateFrameInputNode(inputProps);
            newInput.AddOutgoingConnection(outResult.DeviceOutputNode);
            newInput.Stop();
            newInput.QuantumStarted += OnQuantumStarted;

            lock (gate)
            {
                if (disposed)
                {
                    newInput.QuantumStarted -= OnQuantumStarted;
                    newInput.Dispose();
                    outResult.DeviceOutputNode.Dispose();
                    newGraph.Dispose();
                    return;
                }
                graph = newGraph;
                outputNode = outResult.DeviceOutputNode;
                inputNode = newInput;
            }
        }
        catch (Exception ex)
        {
            graphFailed = true;
            Log.Error("EditorAudioEngine.Init", ex);
        }
    }

    private unsafe void OnQuantumStarted(AudioFrameInputNode sender, FrameInputNodeQuantumStartedEventArgs args)
    {
        int required = args.RequiredSamples;
        if (required <= 0 || disposed) return;

        EditSequence seq;
        TimeSpan dur;
        bool isPlaying;
        lock (gate)
        {
            if (!playing || disposed) return;
            seq = sequence;
            dur = duration;
            isPlaying = playing;
        }
        if (!isPlaying || dur <= TimeSpan.Zero) return;

        long startFrame = Interlocked.Read(ref currentSampleFrame);
        long totalFrames = (long)Math.Round(dur.TotalSeconds * SampleRate);
        if (startFrame >= totalFrames)
        {
            lock (gate)
            {
                if (!playing) return;
                playGeneration++;
                playing = false;
                playAnchorPosition = dur;
            }
            _ = Task.Run(() =>
            {
                try { inputNode?.Stop(); graph?.Stop(); } catch { }
                PlaybackEnded?.Invoke();
            });
            return;
        }

        int framesToWrite = (int)Math.Min(required, totalFrames - startFrame);
        var audioFrame = new AudioFrame((uint)(required * Channels * sizeof(float)));
        using (var buffer = audioFrame.LockBuffer(AudioBufferAccessMode.Write))
        using (var reference = buffer.CreateReference())
        {
            var access = reference.As<IMemoryBufferByteAccess>();
            access.GetBuffer(out byte* rawPtr, out uint capacity);
            int maxFloats = (int)(capacity / sizeof(float));
            var dst = new Span<float>(rawPtr, Math.Min(required * Channels, maxFloats));
            dst.Clear();

            int written = 0;
            while (written < framesToWrite)
            {
                long frameCursor = startFrame + written;
                var blockStart = BlockStartAt(dur, frameCursor);
                var blockEnd = BlockEndAt(dur, blockStart);
                long blockStartFrame = (long)Math.Round(blockStart.TotalSeconds * SampleRate);
                long blockEndFrame = (long)Math.Round(blockEnd.TotalSeconds * SampleRate);
                int framesInBlock = (int)Math.Max(1, Math.Min(framesToWrite - written, blockEndFrame - frameCursor));

                float[]? samples = null;
                bool needsWarm = false;
                lock (gate)
                {
                    if (ReferenceEquals(sequence, seq) && sequenceBlockIndex.TryGetValue(blockStart.Ticks, out var info))
                    {
                        if (!blockCache.TryGetValue(info.Key, out samples))
                            needsWarm = !inFlight.ContainsKey(info.Key) && queuedWarmStarts.Add(blockStart.Ticks);
                    }
                    else
                    {
                        needsWarm = queuedWarmStarts.Add(blockStart.Ticks);
                    }
                }

                if (needsWarm)
                {
                    // Dispatch completely off the real-time AudioGraph thread so slicing, hashing,
                    // and FFmpeg process spawning never block an audio quantum.
                    ScheduleBlockRender(seq, blockStart, blockEnd, speculative: false);
                }
                else if (samples != null && samples.Length > 0)
                {
                    int srcFrame = (int)(frameCursor - blockStartFrame);
                    int srcIndex = srcFrame * Channels;
                    int dstIndex = written * Channels;
                    int copyFloats = Math.Min(framesInBlock * Channels, samples.Length - srcIndex);
                    if (srcIndex >= 0 && copyFloats > 0)
                    {
                        samples.AsSpan(srcIndex, copyFloats).CopyTo(dst.Slice(dstIndex, copyFloats));
                    }
                }

                written += framesInBlock;
            }
        }

        try { sender.AddFrame(audioFrame); }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }

        long nextFrame = Interlocked.Add(ref currentSampleFrame, framesToWrite);
        if (nextFrame >= totalFrames)
        {
            lock (gate)
            {
                playGeneration++;
                playing = false;
                playAnchorPosition = dur;
            }
            _ = Task.Run(() =>
            {
                try { inputNode?.Stop(); graph?.Stop(); } catch { }
                PlaybackEnded?.Invoke();
            });
        }
        else
        {
            // Keep two blocks warm ahead of cursor using zero-allocation O(1) checks on the audio thread
            var curBlock = BlockStartAt(dur, nextFrame);
            for (int ahead = 1; ahead <= 2; ahead++)
            {
                var nextBlock = curBlock + TimeSpan.FromTicks(BlockLength.Ticks * ahead);
                if (nextBlock >= dur) break;
                bool needsAhead = false;
                lock (gate)
                {
                    if (ReferenceEquals(sequence, seq) && sequenceBlockIndex.TryGetValue(nextBlock.Ticks, out var info))
                    {
                        if (!blockCache.ContainsKey(info.Key) && !inFlight.ContainsKey(info.Key))
                            needsAhead = queuedWarmStarts.Add(nextBlock.Ticks);
                    }
                    else
                    {
                        needsAhead = queuedWarmStarts.Add(nextBlock.Ticks);
                    }
                }
                if (needsAhead) ScheduleBlockRender(seq, nextBlock, BlockEndAt(dur, nextBlock), speculative: true);
            }
        }
    }

    private void ScheduleBlockRender(EditSequence seq, TimeSpan blockStart, TimeSpan blockEnd, bool speculative)
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (disposed) return;
                var (key, slice) = GetBlockInfo(seq, blockStart, blockEnd);
                _ = EnsureBlockAsync(key, slice, speculative);
            }
            finally
            {
                lock (gate) queuedWarmStarts.Remove(blockStart.Ticks);
            }
        });
    }

    public void WarmAround(TimeSpan position)
    {
        EditSequence seq;
        TimeSpan dur;
        lock (gate)
        {
            if (disposed || duration <= TimeSpan.Zero) return;
            seq = sequence;
            dur = duration;
        }

        long frame = (long)Math.Round(Math.Clamp(position.TotalSeconds, 0, dur.TotalSeconds) * SampleRate);
        var first = BlockStartAt(dur, frame);
        ScheduleBlockRender(seq, first, BlockEndAt(dur, first), speculative: false);

        for (int ahead = 1; ahead <= 2; ahead++)
        {
            var next = first + TimeSpan.FromTicks(BlockLength.Ticks * ahead);
            if (next >= dur) break;
            ScheduleBlockRender(seq, next, BlockEndAt(dur, next), speculative: true);
        }
    }

    private Task<float[]> EnsureBlockAsync(string key, EditSequence slice, bool speculative)
    {
        lock (gate)
        {
            if (disposed) return Task.FromResult(Array.Empty<float>());
            if (blockCache.TryGetValue(key, out var hit))
            {
                lru.Remove(key);
                lru.AddLast(key);
                return Task.FromResult(hit);
            }
            if (inFlight.TryGetValue(key, out var existing)) return existing;
            activeCts ??= new CancellationTokenSource();
            var ct = activeCts.Token;
            var task = Task.Run(() => RenderBlockAsync(key, slice, speculative, ct), ct);
            inFlight[key] = task;
            return task;
        }
    }

    private async Task<float[]> RenderBlockAsync(string key, EditSequence slice, bool speculative, CancellationToken ct)
    {
        if (!speculative)
        {
            Interlocked.Increment(ref demandWaiters);
            CancelSpeculative();
        }
        try
        {
            await renderGate.WaitAsync(ct).ConfigureAwait(false);
            CancellationTokenSource? linked = null;
            try
            {
                if (speculative && Volatile.Read(ref demandWaiters) > 0) return [];
                lock (gate)
                {
                    if (blockCache.TryGetValue(key, out var hit)) return hit;
                }

                var renderCt = ct;
                if (speculative)
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lock (gate)
                    {
                        if (Volatile.Read(ref demandWaiters) > 0) return [];
                        speculativeCts = linked;
                    }
                    renderCt = linked.Token;
                }

                var pcm = await renderer.RenderPreviewAudioAsync(slice, renderCt).ConfigureAwait(false);
                lock (gate)
                {
                    if (!disposed)
                    {
                        blockCache[key] = pcm;
                        lru.Remove(key);
                        lru.AddLast(key);
                        while (blockCache.Count > MaxCachedBlocks && lru.First is { } oldest)
                        {
                            blockCache.Remove(oldest.Value);
                            lru.RemoveFirst();
                        }
                    }
                }
                return pcm;
            }
            finally
            {
                if (linked != null)
                {
                    lock (gate)
                    {
                        if (ReferenceEquals(speculativeCts, linked)) speculativeCts = null;
                    }
                    linked.Dispose();
                }
                renderGate.Release();
            }
        }
        catch (OperationCanceledException) { return []; }
        catch (Exception ex)
        {
            Log.Error("EditorAudioEngine.RenderBlock", ex);
            return [];
        }
        finally
        {
            if (!speculative) Interlocked.Decrement(ref demandWaiters);
            lock (gate) inFlight.Remove(key);
        }
    }

    private void CancelSpeculative()
    {
        lock (gate)
        {
            try { speculativeCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private static TimeSpan BlockStartAt(TimeSpan totalDuration, long frame)
    {
        long blockFrames = (long)BlockLength.TotalSeconds * SampleRate;
        long index = Math.Max(0, frame / blockFrames);
        var start = TimeSpan.FromSeconds(index * BlockLength.TotalSeconds);
        return start >= totalDuration ? TimeSpan.Zero : start;
    }

    private static TimeSpan BlockEndAt(TimeSpan totalDuration, TimeSpan start)
    {
        var end = start + BlockLength;
        return end > totalDuration ? totalDuration : end;
    }

    private static EditSequence SliceForAudio(EditSequence source, TimeSpan start, TimeSpan end)
    {
        var readFrom = start > TimeSpan.Zero
            ? TimeSpan.FromTicks(Math.Max(0, start.Ticks - TimeSpan.FromMilliseconds(350).Ticks))
            : TimeSpan.Zero;
        return PreviewWindow.Slice(source, start, end, readFrom);
    }

    private static string AudioSignature(EditSequence slice)
    {
        bool soloAdded = slice.HasSoloedAddedAudio;
        var sb = new StringBuilder(256);
        sb.Append(slice.Duration.Ticks).Append(':').Append(slice.PreviewPreroll.Ticks).Append(':').Append(soloAdded ? '1' : '0');
        foreach (var s in slice.Segments)
        {
            sb.Append('|').Append(s.Source.Path).Append(':').Append(s.In.Ticks).Append('-').Append(s.Out.Ticks)
              .Append('@').Append(Number(s.PlaybackRate)).Append(s.PreservePitch ? 'P' : 'p');
            bool solo = s.Tracks.Any(t => !t.IsDetached && t.Solo);
            foreach (var t in s.Tracks)
            {
                if (soloAdded || t.IsDetached || t.Muted || (solo && !t.Solo) || t.Gain <= 0) continue;
                sb.Append(',').Append(t.StreamIndex).Append('=').Append(Number(t.Gain));
                foreach (var fx in t.AudioEffects)
                    if (fx.Enabled) sb.Append(';').Append((int)fx.Kind).Append(':').Append(Number(fx.Amount));
            }
        }
        foreach (var item in slice.Elements)
        {
            if (item.Kind != ElementKind.Audio || item.AudioMuted || (soloAdded && !item.AudioSolo) || item.Gain <= 0) continue;
            sb.Append('#').Append(item.Value).Append(':').Append(item.AudioStreamIndex).Append(':')
              .Append(item.Start.Ticks).Append(':').Append(item.Length.Ticks).Append(':').Append(item.SourceOffset.Ticks)
              .Append('@').Append(Number(item.Gain)).Append('/').Append(Number(item.PlaybackRate)).Append(item.PreservePitch ? 'P' : 'p');
            foreach (var fx in item.LayerEffects)
                if (fx.Enabled) sb.Append(';').Append((int)fx.Kind).Append(':').Append(Number(fx.Amount));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public void Dispose()
    {
        AudioGraph? g;
        AudioDeviceOutputNode? o;
        AudioFrameInputNode? i;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            playing = false;
            g = graph; graph = null;
            o = outputNode; outputNode = null;
            i = inputNode; inputNode = null;
            blockCache.Clear();
            lru.Clear();
            inFlight.Clear();
            try { activeCts?.Cancel(); } catch { }
            try { speculativeCts?.Cancel(); } catch { }
        }

        if (i != null)
        {
            try { i.QuantumStarted -= OnQuantumStarted; } catch { }
            try { i.Stop(); i.Dispose(); } catch { }
        }
        try { o?.Dispose(); } catch { }
        try { g?.Stop(); g?.Dispose(); } catch { }
    }
}
