using UnityEngine;

namespace BoxroomMultiRoom;

internal static class ElevatorCue
{
    internal static AudioClip Load()
    {
        using var stream = typeof(Core).Assembly.GetManifestResourceStream("MultiRoom.Elevator.wav");
        if (stream == null) return null;
        using var wav = new BinaryReader(stream);
        if (wav.ReadUInt32() != 0x46464952 || wav.ReadUInt32() != stream.Length - 8 ||
            wav.ReadUInt32() != 0x45564157) throw new InvalidDataException("Invalid RIFF header.");
        int rate = 0, channels = 0;
        while (stream.Position + 8 <= stream.Length)
        {
            uint type = wav.ReadUInt32();
            uint length = wav.ReadUInt32();
            long next = stream.Position + length + (length % 2);
            if (next > stream.Length) throw new InvalidDataException("Truncated WAV.");
            if (type == 0x20746D66 && length >= 16)
            {
                int format = wav.ReadUInt16();
                channels = wav.ReadUInt16();
                rate = wav.ReadInt32();
                _ = wav.ReadUInt32();
                _ = wav.ReadUInt16();
                int bits = wav.ReadUInt16();
                if (format != 1 || channels is < 1 or > 2 || bits != 16 || rate is < 8000 or > 96000)
                    throw new InvalidDataException("Expected mono or stereo PCM16 WAV.");
            }
            if (type == 0x61746164 && channels != 0 && length > 0 && length <= 8 * 1024 * 1024 &&
                length % (channels * 2) == 0)
            {
                var samples = new float[length / 2];
                for (int i = 0; i < samples.Length; i++) samples[i] = wav.ReadInt16() / 32768f;
                var clip = AudioClip.Create("Elevator Foley", samples.Length / channels, channels, rate, false);
                if (!clip.SetData(samples, 0)) throw new InvalidDataException("Could not populate clip.");
                return clip;
            }
            stream.Position = next;
        }
        throw new InvalidDataException("WAV audio data is missing.");
    }
}
