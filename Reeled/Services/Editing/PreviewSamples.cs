using System.Buffers.Binary;

namespace Reeled.Services.Editing;

/// <summary>Reads the two streams in the short AVI files written by the preview renderer.</summary>
internal sealed class PreviewSamples
{
    public const int AudioRate = 48000, AudioChannels = 2, BytesPerAudioFrame = AudioChannels * 2;

    public byte[] Video { get; }
    public (int Offset, int Length)[] Frames { get; }
    public byte[] Audio { get; }

    public PreviewSamples(byte[] data, TimeSpan duration)
    {
        if (data.Length < 12 || !data.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !data.AsSpan(8, 4).SequenceEqual("AVI "u8)) throw new InvalidDataException("Invalid preview container.");

        Video = data;
        Audio = new byte[(int)Math.Round(duration.TotalSeconds * AudioRate) * BytesPerAudioFrame];
        var frames = new List<(int, int)>();
        int audioOffset = 0;
        ReadChunks(12, data.Length, inMedia: false);
        Frames = frames.ToArray();
        if (Frames.Length == 0 || audioOffset == 0)
            throw new InvalidDataException("The preview block is missing video or audio samples.");

        void ReadChunks(int start, int end, bool inMedia)
        {
            for (int offset = start; offset <= end - 8;)
            {
                var type = data.AsSpan(offset, 4);
                int length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 4, 4));
                int payload = offset + 8;
                if (length < 0 || length > end - payload) throw new InvalidDataException("Invalid preview chunk size.");
                if (type.SequenceEqual("LIST"u8) && length >= 4 &&
                    (data.AsSpan(payload, 4).SequenceEqual("movi"u8) ||
                     (inMedia && data.AsSpan(payload, 4).SequenceEqual("rec "u8))))
                    ReadChunks(payload + 4, payload + length, inMedia: true);
                else if (inMedia && length > 0)
                {
                    if (type.SequenceEqual("00dc"u8)) frames.Add((payload, length));
                    else if (type.SequenceEqual("01wb"u8))
                    {
                        int count = Math.Min(length, Audio.Length - audioOffset);
                        data.AsSpan(payload, count).CopyTo(Audio.AsSpan(audioOffset));
                        audioOffset += count;
                    }
                }
                offset = payload + length + (length & 1);
            }
        }
    }
}
