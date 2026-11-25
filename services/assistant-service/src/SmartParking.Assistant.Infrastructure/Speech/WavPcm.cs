namespace SmartParking.Assistant.Infrastructure.Speech;

/// <summary>Reads 16-bit mono PCM WAV and resamples it to <see cref="SpeechAudioFormat.SampleRate"/>.</summary>
public static class WavPcm
{
    /// <returns>16-bit little-endian mono PCM at <see cref="SpeechAudioFormat.SampleRate"/> Hz.</returns>
    /// <exception cref="InvalidDataException">Not a 16-bit mono PCM WAV.</exception>
    public static byte[] ToSpeechFormat(byte[] wav)
    {
        var (sampleRate, pcm) = Parse(wav);
        return Resample(pcm, sampleRate, SpeechAudioFormat.SampleRate);
    }

    public static (int SampleRate, byte[] Pcm) Parse(byte[] wav)
    {
        if (wav.Length < 12 || wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F'
            || wav[8] != 'W' || wav[9] != 'A' || wav[10] != 'V' || wav[11] != 'E')
            throw new InvalidDataException("Not a WAV file.");

        int? sampleRate = null;
        var pos = 12;
        while (pos + 8 <= wav.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(wav, pos, 4);
            var size = BitConverter.ToInt32(wav, pos + 4);
            var body = pos + 8;
            if (size < 0 || body + size > wav.Length) size = wav.Length - body;   // header has a wrong size (streamed) → read to the end

            if (id == "fmt ")
            {
                var format = BitConverter.ToInt16(wav, body);
                var channels = BitConverter.ToInt16(wav, body + 2);
                var bits = BitConverter.ToInt16(wav, body + 14);
                if (format != 1 || channels != 1 || bits != 16)
                    throw new InvalidDataException($"Expected 16-bit mono PCM, got format={format}, channels={channels}, bits={bits}.");
                sampleRate = BitConverter.ToInt32(wav, body + 4);
            }
            else if (id == "data")
            {
                if (sampleRate is null) throw new InvalidDataException("Missing fmt chunk before data.");
                return (sampleRate.Value, wav[body..(body + (size & ~1))]);
            }
            pos = body + size + (size & 1);   // chunks are padded to an even byte count
        }
        throw new InvalidDataException("No data chunk.");
    }

    /// <summary>Linear interpolation – good enough for speech (22,050 → 24,000 Hz).</summary>
    public static byte[] Resample(byte[] pcm, int fromRate, int toRate)
    {
        if (fromRate == toRate) return pcm;
        var input = new short[pcm.Length / 2];
        Buffer.BlockCopy(pcm, 0, input, 0, input.Length * 2);
        if (input.Length == 0) return [];

        var outputLength = (int)((long)input.Length * toRate / fromRate);
        var output = new short[outputLength];
        var step = (double)fromRate / toRate;
        for (var i = 0; i < outputLength; i++)
        {
            var position = i * step;
            var left = (int)position;
            var right = Math.Min(left + 1, input.Length - 1);
            var fraction = position - left;
            output[i] = (short)Math.Round(input[left] + (input[right] - input[left]) * fraction);
        }

        var bytes = new byte[outputLength * 2];
        Buffer.BlockCopy(output, 0, bytes, 0, bytes.Length);
        return bytes;
    }
}
