using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanDrop.Protocol;

/// <summary>
/// Reads and writes length-prefixed JSON control frames over a stream.
/// Frame layout on the wire: [4-byte big-endian length][UTF-8 JSON payload].
/// Raw file bytes are streamed separately (the receiver knows each file's size from
/// the preceding <see cref="MessageType.FileBegin"/> frame).
/// </summary>
public static class MessageChannel
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static byte[] Serialize(ControlMessage message)
        => JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);

    public static ControlMessage Deserialize(ReadOnlySpan<byte> utf8Json)
        => JsonSerializer.Deserialize<ControlMessage>(utf8Json, JsonOptions)
           ?? throw new InvalidDataException("Empty control message.");

    public static async Task WriteAsync(Stream stream, ControlMessage message, CancellationToken ct)
    {
        byte[] payload = Serialize(message);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<ControlMessage> ReadAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = await ReadExactAsync(stream, 4, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 0 || length > AppProtocol.MaxControlFrameSize)
            throw new InvalidDataException($"Invalid control frame length: {length}.");
        byte[] payload = await ReadExactAsync(stream, length, ct).ConfigureAwait(false);
        return Deserialize(payload);
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes, or throws if the stream ends first.</summary>
    public static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken ct)
    {
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Connection closed before the expected data was received.");
            offset += read;
        }
        return buffer;
    }
}
