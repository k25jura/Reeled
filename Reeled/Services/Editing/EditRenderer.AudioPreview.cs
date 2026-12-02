using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    internal const int PreviewAudioRate = 48000;
    internal const int PreviewAudioChannels = 2;

    /// <summary>Renders an audio-only 48 kHz stereo float32 PCM block directly to memory without touching video streams.</summary>
    internal async Task<float[]> RenderPreviewAudioAsync(EditSequence sequence, CancellationToken ct)
    {
        var outputDuration = sequence.Duration - sequence.PreviewPreroll;
        if (outputDuration <= TimeSpan.Zero) return [];

        bool soloAddedAudio = sequence.HasSoloedAddedAudio;
        var timelineDuration = sequence.Duration;

        var segmentTracks = new TrackMix[sequence.Segments.Length][];
        bool anyAudio = false;
        for (int i = 0; i < sequence.Segments.Length; i++)
        {
            var s = sequence.Segments[i];
            bool solo = s.Tracks.Any(t => !t.IsDetached && t.Solo);
            var active = soloAddedAudio
                ? []
                : s.Tracks.Where(t => !t.IsDetached && !t.Muted && (!solo || t.Solo) && t.Gain > 0).ToArray();
            segmentTracks[i] = active;
            if (active.Length > 0) anyAudio = true;
        }

        var audioElements = sequence.Elements.Where(item =>
            item.Kind == ElementKind.Audio && item.Start < timelineDuration &&
            !item.AudioMuted && (!soloAddedAudio || item.AudioSolo) && item.Gain > 0).ToArray();
        if (audioElements.Length > 0) anyAudio = true;

        if (!anyAudio) return [];

        var args = new List<string>(32) { "-nostdin", "-hide_banner", "-v", "error", "-filter_complex_threads", "2" };
        var graph = new List<string>();
        var segmentInputs = new StringBuilder();
        int inputIndex = 0;

        for (int i = 0; i < sequence.Segments.Length; i++)
        {
            var s = sequence.Segments[i];
            string duration = Number(s.Duration.TotalSeconds);
            var active = segmentTracks[i];
            if (active.Length == 0)
            {
                graph.Add($"anullsrc=r={PreviewAudioRate}:cl=stereo,atrim=duration={duration}[a{i}]");
            }
            else
            {
                var preroll = VideoReadPreroll(s);
                string prerollStr = Number(preroll.TotalSeconds);
                int segInput = inputIndex++;
                args.AddRange([
                    "-vn", "-sn", "-dn",
                    "-ss", Number((s.In - preroll).TotalSeconds),
                    "-t", Number((s.SourceDuration + preroll).TotalSeconds),
                    "-i", Path.GetFullPath(s.Source.Path)
                ]);

                var tracks = new StringBuilder();
                foreach (var t in active)
                {
                    string label = $"[a{i}_{t.StreamIndex}]";
                    graph.Add($"[{segInput}:{t.StreamIndex}]atrim=start={prerollStr},asetpts=PTS-STARTPTS," +
                        $"aresample={PreviewAudioRate}:async=1:first_pts=0{AudioSpeed(s.PlaybackRate, s.PreservePitch)}," +
                        $"aformat=sample_fmts=fltp:channel_layouts=stereo,volume={Number(t.Gain)}{AudioFilters(t.AudioEffects)}," +
                        $"apad,atrim=duration={duration}{label}");
                    tracks.Append(label);
                }
                graph.Add($"anullsrc=r={PreviewAudioRate}:cl=stereo,atrim=duration={duration}[silence{i}]");
                graph.Add($"[silence{i}]{tracks}amix=inputs={active.Length + 1}:duration=first:normalize=0[a{i}]");
            }
            segmentInputs.Append($"[a{i}]");
        }

        int partCount = sequence.Segments.Length;
        if (sequence.Duration > sequence.VideoDuration)
        {
            string extra = Number((sequence.Duration - sequence.VideoDuration).TotalSeconds);
            graph.Add($"anullsrc=r={PreviewAudioRate}:cl=stereo,atrim=duration={extra}[taila]");
            segmentInputs.Append("[taila]");
            partCount++;
        }

        if (partCount == 0)
            graph.Add($"anullsrc=r={PreviewAudioRate}:cl=stereo,atrim=duration={Number(timelineDuration.TotalSeconds)}[basea]");
        else if (partCount == 1)
            graph.Add($"{segmentInputs}anull[basea]");
        else
            graph.Add($"{segmentInputs}concat=n={partCount}:v=0:a=1[basea]");

        var audioLabels = new List<string> { "[basea]" };
        for (int i = 0; i < audioElements.Length; i++)
        {
            var item = audioElements[i];
            int itemInput = inputIndex++;
            args.AddRange([
                "-vn", "-sn", "-dn",
                "-ss", Number(item.SourceOffset.TotalSeconds),
                "-t", Number(item.Length.TotalSeconds * item.PlaybackRate),
                "-i", item.Value
            ]);
            long samples = (long)Math.Round(item.Start.TotalSeconds * PreviewAudioRate);
            string label = $"[extra{i}]";
            string stream = item.AudioStreamIndex is int embedded
                ? embedded.ToString(CultureInfo.InvariantCulture)
                : "a:0";
            graph.Add($"[{itemInput}:{stream}]asetpts=PTS-STARTPTS,aresample={PreviewAudioRate},aformat=channel_layouts=stereo," +
                $"volume={Number(item.Gain)}{AudioSpeed(item.PlaybackRate, item.PreservePitch)}{AudioFilters(item.LayerEffects)}," +
                $"atrim=duration={Number(item.Length.TotalSeconds)},adelay={samples}S:all=1{label}");
            audioLabels.Add(label);
        }

        string mixOut = "[mixed]";
        if (audioLabels.Count == 1)
            graph.Add("[basea]anull[mixed]");
        else
            graph.Add($"{string.Concat(audioLabels)}amix=inputs={audioLabels.Count}:duration=first:normalize=0{mixOut}");

        string trimPrefix = sequence.PreviewPreroll > TimeSpan.Zero
            ? $"atrim=start={Number(sequence.PreviewPreroll.TotalSeconds)}:duration={Number(outputDuration.TotalSeconds)}"
            : $"atrim=duration={Number(outputDuration.TotalSeconds)}";
        graph.Add($"{mixOut}{trimPrefix},asetpts=PTS-STARTPTS,aformat=sample_fmts=flt:channel_layouts=stereo:sample_rates={PreviewAudioRate}[audio]");

        args.AddRange([
            "-filter_complex", string.Join(";", graph),
            "-map", "[audio]",
            "-c:a", "pcm_f32le",
            "-ar", PreviewAudioRate.ToString(CultureInfo.InvariantCulture),
            "-ac", PreviewAudioChannels.ToString(CultureInfo.InvariantCulture),
            "-f", "f32le",
            "pipe:1"
        ]);

        var bytes = await CaptureAsync(Ffmpeg, args, ct).ConfigureAwait(false);
        int floatCount = bytes.Length / sizeof(float);
        if (floatCount <= 0) return [];
        var samplesOut = new float[floatCount];
        MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, floatCount * sizeof(float))).CopyTo(samplesOut);
        return samplesOut;
    }
}
