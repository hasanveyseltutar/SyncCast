using System.Buffers.Binary;

namespace SyncCast.Dsp;

/// <summary>
/// Custom stereo IMA-ADPCM 4:1 audio codec.
/// Each 20 ms packet carries its own initial predictor and step index for both channels,
/// making every packet independently decodable with zero error propagation on Wi-Fi packet loss.
/// </summary>
public sealed class ImaAdpcmCodec
{
    public static readonly int[] IndexTable =
    {
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    };

    public static readonly int[] StepTable =
    {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
        19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    };

    private int _stepIndexL;
    private int _stepIndexR;

    public static int GetEncodedByteLength(int frameSamples) => 8 + Math.Max(0, frameSamples - 1);

    /// <summary>
    /// Encodes interleaved stereo float samples [-1, 1] into a self-contained IMA-ADPCM stereo block.
    /// Layout: [predL:i16][idxL:u8][0:u8][predR:i16][idxR:u8][0:u8][packed (nibbleR&lt;&lt;4 | nibbleL) * (frameSamples-1)]
    /// </summary>
    public int EncodeStereoBlock(ReadOnlySpan<float> interleavedStereo, Span<byte> destination)
    {
        int frames = interleavedStereo.Length / 2;
        if (frames <= 0) return 0;

        int required = GetEncodedByteLength(frames);
        if (destination.Length < required)
            throw new ArgumentException("Destination buffer too small for IMA-ADPCM block.");

        int predL = FloatToInt16(interleavedStereo[0]);
        int predR = FloatToInt16(interleavedStereo[1]);
        int idxL = _stepIndexL;
        int idxR = _stepIndexR;

        BinaryPrimitives.WriteInt16LittleEndian(destination[0..2], (short)predL);
        destination[2] = (byte)idxL;
        destination[3] = 0;

        BinaryPrimitives.WriteInt16LittleEndian(destination[4..6], (short)predR);
        destination[6] = (byte)idxR;
        destination[7] = 0;

        int outOffset = 8;
        for (int i = 1; i < frames; i++)
        {
            int sL = FloatToInt16(interleavedStereo[i * 2]);
            int sR = FloatToInt16(interleavedStereo[i * 2 + 1]);

            int nibL = EncodeSample(sL, ref predL, ref idxL);
            int nibR = EncodeSample(sR, ref predR, ref idxR);

            destination[outOffset++] = (byte)((nibR << 4) | (nibL & 0x0F));
        }

        _stepIndexL = idxL;
        _stepIndexR = idxR;
        return required;
    }

    public static void DecodeStereoBlock(ReadOnlySpan<byte> source, int frames, Span<float> destInterleavedStereo)
    {
        if (frames <= 0 || source.Length < GetEncodedByteLength(frames))
            throw new ArgumentException("Invalid IMA-ADPCM source block.");

        int predL = BinaryPrimitives.ReadInt16LittleEndian(source[0..2]);
        int idxL = Math.Clamp((int)source[2], 0, 88);
        int predR = BinaryPrimitives.ReadInt16LittleEndian(source[4..6]);
        int idxR = Math.Clamp((int)source[6], 0, 88);

        const float inv = 1f / 32768f;
        destInterleavedStereo[0] = predL * inv;
        destInterleavedStereo[1] = predR * inv;

        int inOffset = 8;
        for (int i = 1; i < frames; i++)
        {
            byte packed = source[inOffset++];
            int nibL = packed & 0x0F;
            int nibR = (packed >> 4) & 0x0F;

            DecodeSample(nibL, ref predL, ref idxL);
            DecodeSample(nibR, ref predR, ref idxR);

            destInterleavedStereo[i * 2] = predL * inv;
            destInterleavedStereo[i * 2 + 1] = predR * inv;
        }
    }

    private static int EncodeSample(int sample, ref int predictor, ref int index)
    {
        int step = StepTable[index];
        int diff = sample - predictor;
        int nibble = 0;

        if (diff < 0)
        {
            nibble = 8;
            diff = -diff;
        }

        int delta = step >> 3;
        if (diff >= step)
        {
            nibble |= 4;
            diff -= step;
            delta += step;
        }
        if (diff >= (step >> 1))
        {
            nibble |= 2;
            diff -= step >> 1;
            delta += step >> 1;
        }
        if (diff >= (step >> 2))
        {
            nibble |= 1;
            delta += step >> 2;
        }

        predictor += (nibble & 8) != 0 ? -delta : delta;
        predictor = Math.Clamp(predictor, -32768, 32767);
        index = Math.Clamp(index + IndexTable[nibble], 0, 88);
        return nibble;
    }

    private static void DecodeSample(int nibble, ref int predictor, ref int index)
    {
        int step = StepTable[index];
        int delta = step >> 3;
        if ((nibble & 4) != 0) delta += step;
        if ((nibble & 2) != 0) delta += step >> 1;
        if ((nibble & 1) != 0) delta += step >> 2;

        predictor += (nibble & 8) != 0 ? -delta : delta;
        predictor = Math.Clamp(predictor, -32768, 32767);
        index = Math.Clamp(index + IndexTable[nibble], 0, 88);
    }

    private static int FloatToInt16(float sample)
    {
        int v = (int)MathF.Round(sample * 32767f);
        return Math.Clamp(v, -32768, 32767);
    }

    /// <summary>
    /// Diagnostic round-trip SNR verification for automated engineering tests.
    /// </summary>
    public static (double snrDb, double compressionRatio) RunSelfTest()
    {
        const int frames = 960;
        float[] input = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            input[i * 2] = MathF.Sin(2f * MathF.PI * 440f * i / 48000f) * 0.7f;
            input[i * 2 + 1] = MathF.Sin(2f * MathF.PI * 660f * i / 48000f) * 0.6f;
        }

        var codec = new ImaAdpcmCodec();
        byte[] encoded = new byte[GetEncodedByteLength(frames)];
        // Prime step index with one warm-up frame
        codec.EncodeStereoBlock(input, encoded);
        int encodedLen = codec.EncodeStereoBlock(input, encoded);

        float[] decoded = new float[frames * 2];
        DecodeStereoBlock(encoded, frames, decoded);

        double sigPow = 0, errPow = 0;
        for (int i = 0; i < input.Length; i++)
        {
            double s = input[i];
            double e = input[i] - decoded[i];
            sigPow += s * s;
            errPow += e * e;
        }

        double snrDb = errPow > 1e-12 ? 10.0 * Math.Log10(sigPow / errPow) : 99.0;
        double ratio = (double)(frames * 4) / encodedLen;
        return (Math.Round(snrDb, 2), Math.Round(ratio, 2));
    }
}
