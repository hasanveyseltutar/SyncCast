using System.Buffers.Binary;
using SyncCast.Audio;
using SyncCast.Models;

namespace SyncCast.Dsp;

/// <summary>
/// Builds compact 24-byte header + encoded audio binary packets for WebSocket transmission.
/// </summary>
public sealed class AudioPacketBuilder
{
    public const ushort Magic = 0x5343; // "SC"
    public const byte PacketTypeAudio = 0x01;
    public const int HeaderSize = 24;

    private readonly ImaAdpcmCodec _adpcm = new();
    private uint _sequence;

    public byte[] BuildPacket(
        ReadOnlySpan<float> stereo48k,
        AudioCodecMode codec,
        long serverTimestampUs,
        bool isSyncPulse,
        out int rawByteCount)
    {
        int frames = stereo48k.Length / 2;
        rawByteCount = frames * 4; // 16-bit stereo baseline

        int payloadSize = codec == AudioCodecMode.ImaAdpcm
            ? ImaAdpcmCodec.GetEncodedByteLength(frames)
            : rawByteCount;

        byte[] packet = new byte[HeaderSize + payloadSize];
        Span<byte> hdr = packet.AsSpan(0, HeaderSize);

        BinaryPrimitives.WriteUInt16LittleEndian(hdr[0..2], Magic);
        hdr[2] = PacketTypeAudio;
        hdr[3] = (byte)codec;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], _sequence++);
        BinaryPrimitives.WriteInt64LittleEndian(hdr[8..16], serverTimestampUs);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..20], AudioEngine.TargetSampleRate);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[20..22], (ushort)frames);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[22..24], isSyncPulse ? (ushort)1 : (ushort)0);

        Span<byte> payload = packet.AsSpan(HeaderSize);
        if (codec == AudioCodecMode.ImaAdpcm)
        {
            _adpcm.EncodeStereoBlock(stereo48k, payload);
        }
        else
        {
            WritePcm16(stereo48k, payload);
        }

        return packet;
    }

    public static byte[] EncodePcm16Payload(ReadOnlySpan<float> stereo48k)
    {
        byte[] buf = new byte[stereo48k.Length * 2];
        WritePcm16(stereo48k, buf);
        return buf;
    }

    private static void WritePcm16(ReadOnlySpan<float> stereo, Span<byte> dest)
    {
        for (int i = 0; i < stereo.Length; i++)
        {
            short s = (short)Math.Clamp((int)MathF.Round(stereo[i] * 32767f), -32768, 32767);
            BinaryPrimitives.WriteInt16LittleEndian(dest.Slice(i * 2, 2), s);
        }
    }
}
