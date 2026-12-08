using System.Globalization;
using System.Text;

namespace AiRaccoon.Infrastructure.Embedding.Download;

/// <summary>
///     What the downloader needs to know about a model's ONNX graph before fetching its siblings.
///     <see cref="OutputRanks" /> (#504) carries each output's declared tensor rank — a dynamic axis
///     still counts (rank is the dim COUNT, not each dim's value), so only an output with no shape at
///     all (or a probe that predates this field) has no entry. <see cref="ExternalDataRefs" /> (#764
///     stage 3 P2) carries each initializer's own (offset, length) slice into its external file — two
///     initializers can share a location while reading disjoint byte ranges, which a shared-weights
///     graph relies on.
/// </summary>
public sealed record OnnxGraphProbe(
    IReadOnlyList<string> ExternalDataFiles,
    IReadOnlyList<string> InputNames,
    IReadOnlyList<string> OutputNames,
    int IrVersion,
    int? OpsetVersion,
    IReadOnlyDictionary<string, int>? OutputRanks = null,
    IReadOnlyList<OnnxExternalDataRef>? ExternalDataRefs = null)
{
    /// <summary>The model's <c>metadata_props</c>, e.g. the <c>COREML_CACHE_KEY</c> ONNX Runtime's CoreML provider reads.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>
///     One initializer's external_data entry: the file it reads (<see cref="Location" />) and
///     the byte range within it (<see cref="Offset" />, <see cref="Length" />).
/// </summary>
public sealed record OnnxExternalDataRef(string InitializerName, string Location, long Offset, long Length);

/// <summary>The file is not a parseable ONNX protobuf (or the graph is malformed).</summary>
public sealed class OnnxProbeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Parses ONNX ModelProto bytes into the graph facts the downloader needs.</summary>
public interface IOnnxGraphProbeReader
{
    /// <summary>Throws <see cref="OnnxProbeException" /> when the bytes are not a valid ONNX protobuf.</summary>
    OnnxGraphProbe Read(byte[] onnxBytes);
}

/// <summary>
///     Reads the ONNX ModelProto with a minimal hand-rolled protobuf wire-format walker (no
///     protobuf dependency): ir_version, opset_import, graph inputs/outputs, and — the load-bearing
///     part — each initializer's external_data entries (D4 m6): the official bge-m3 export is a
///     stub model.onnx plus a 2.11 GiB model.onnx_data sibling that only the protobuf can name.
///     Unknown fields are skipped by wire type; malformed input fails with an actionable message.
///     Stateless and injectable; file I/O is the caller's job (the service reads the stub it
///     downloaded and passes the bytes).
/// </summary>
public sealed class OnnxGraphProbeReader : IOnnxGraphProbeReader
{
    private const int MaxDepth = 16;

    public OnnxGraphProbe Read(byte[] onnxBytes)
    {
        var builder = new ProbeBuilder();
        try
        {
            WalkModel(onnxBytes, builder, 0);
        }
        catch (OnnxProbeException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            throw new OnnxProbeException("the file is not a valid ONNX protobuf (malformed field data)", ex);
        }

        return builder.Build();
    }

    private static void WalkModel(ReadOnlySpan<byte> message, ProbeBuilder builder, int depth)
    {
        GuardDepth(depth);
        var reader = new ProtoReader(message);
        while (reader.TryTag(out var field, out var wireType))
        {
            switch (field, wireType)
            {
                case (1, 0): // ir_version
                    builder.IrVersion = (int)reader.ReadVarint();
                    break;
                case (2, 2): // producer_name
                    reader.SkipBytes();
                    break;
                case (7, 2): // graph
                    WalkGraph(reader.ReadBytes(), builder, depth + 1);
                    break;
                case (8, 2): // opset_import
                    WalkOpset(reader.ReadBytes(), builder);
                    break;
                case (14, 2): // metadata_props StringStringEntryProto
                    var (key, value) = WalkStringStringEntry(reader.ReadBytes(), depth + 1);
                    builder.Metadata[key] = value;
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }
    }

    private static void WalkGraph(ReadOnlySpan<byte> message, ProbeBuilder builder, int depth)
    {
        GuardDepth(depth);
        var reader = new ProtoReader(message);
        while (reader.TryTag(out var field, out var wireType))
        {
            switch (field, wireType)
            {
                case (1, 2): // name
                    reader.SkipBytes();
                    break;
                case (5, 2): // initializer
                    WalkTensor(reader.ReadBytes(), builder, depth + 1);
                    break;
                case (11, 2) or (12, 2): // input / output ValueInfoProto
                    builder.AddValueInfo(reader.ReadBytes(), field == 11);
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }
    }

    private static void WalkTensor(ReadOnlySpan<byte> message, ProbeBuilder builder, int depth)
    {
        GuardDepth(depth);
        var reader = new ProtoReader(message);
        var external = false;
        var name = "";
        var location = "";
        var offset = 0L;
        var length = 0L;
        while (reader.TryTag(out var field, out var wireType))
        {
            switch (field, wireType)
            {
                case (1, 0): // dims
                case (2, 0): // data_type
                    reader.ReadVarint();
                    break;
                case (3, 2): // name
                    name = reader.ReadString();
                    break;
                case (13, 2): // external_data StringStringEntryProto
                    var (key, value) = WalkStringStringEntry(reader.ReadBytes(), depth + 1);
                    switch (key)
                    {
                        case "location":
                            location = value;
                            break;
                        case "offset":
                            offset = ParseInt64(value);
                            break;
                        case "length":
                            length = ParseInt64(value);
                            break;
                    }

                    break;
                case (14, 0): // data_location (0 DEFAULT, 1 EXTERNAL)
                    external = reader.ReadVarint() == 1;
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }

        if (external && !string.IsNullOrEmpty(location))
        {
            builder.AddExternalData(location);
            builder.AddExternalDataRef(new OnnxExternalDataRef(name, location, offset, length));
        }
    }

    private static long ParseInt64(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new OnnxProbeException($"the file is not a valid ONNX protobuf (external_data value '{value}' is not an integer)");

    private static StringEntry WalkStringStringEntry(ReadOnlySpan<byte> message, int depth)
    {
        GuardDepth(depth);
        var reader = new ProtoReader(message);
        var key = "";
        var value = "";
        while (reader.TryTag(out var field, out var wireType))
        {
            switch (field, wireType)
            {
                case (1, 2):
                    key = reader.ReadString();
                    break;
                case (2, 2):
                    value = reader.ReadString();
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }

        return new StringEntry(key, value);
    }

    private static void WalkOpset(ReadOnlySpan<byte> message, ProbeBuilder builder)
    {
        var reader = new ProtoReader(message);
        var domain = "";
        while (reader.TryTag(out var field, out var wireType))
        {
            switch (field, wireType)
            {
                case (1, 2):
                    domain = reader.ReadString();
                    break;
                case (2, 0) when domain.Length == 0: // the default-domain opset is the one that matters
                    builder.OpsetVersion = (int)reader.ReadVarint();
                    break;
                case (2, 0):
                    reader.ReadVarint();
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }
    }

    /// <summary>
    ///     Forward-only wire-format reader over a message span. Every read that overruns the
    ///     message throws <see cref="OnnxProbeException" /> with an actionable message.
    /// </summary>
    private static void GuardDepth(int depth)
    {
        if (depth > MaxDepth)
        {
            throw new OnnxProbeException("the file is not a valid ONNX protobuf (message nesting exceeds the depth limit)");
        }
    }

    private ref struct ProtoReader(ReadOnlySpan<byte> message)
    {
        private readonly ReadOnlySpan<byte> _message = message;
        private int _position;

        public bool TryTag(out int field, out int wireType)
        {
            if (_position >= _message.Length)
            {
                field = 0;
                wireType = 0;
                return false;
            }

            var tag = ReadVarint();
            field = (int)(tag >> 3);
            wireType = (int)(tag & 0x7);
            if (field == 0)
            {
                throw new OnnxProbeException("the file is not a valid ONNX protobuf (field number 0 is illegal)");
            }

            return true;
        }

        public ulong ReadVarint()
        {
            ulong value = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                var b = ReadByte();
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return value;
                }
            }

            throw new OnnxProbeException("the file is not a valid ONNX protobuf (varint overflows)");
        }

        public ReadOnlySpan<byte> ReadBytes()
        {
            var length = ReadVarint();
            if (length > int.MaxValue || (ulong)(_message.Length - _position) < length)
            {
                throw new OnnxProbeException("the file is not a valid ONNX protobuf (field length overruns the message)");
            }

            var bytes = _message.Slice(_position, (int)length);
            _position += (int)length;
            return bytes;
        }

        public string ReadString() => Encoding.UTF8.GetString(ReadBytes());

        public void SkipBytes() => _ = ReadBytes();

        public void Skip(int wireType)
        {
            switch (wireType)
            {
                case 0:
                    _ = ReadVarint();
                    break;
                case 1:
                    _position += 8;
                    break;
                case 2:
                    SkipBytes();
                    break;
                case 5:
                    _position += 4;
                    break;
                default:
                    throw new OnnxProbeException($"the file is not a valid ONNX protobuf (unsupported wire type {wireType})");
            }

            if (_position > _message.Length)
            {
                throw new OnnxProbeException("the file is not a valid ONNX protobuf (field overruns the message)");
            }
        }

        private byte ReadByte()
        {
            if (_position >= _message.Length)
            {
                throw new OnnxProbeException("the file is not a valid ONNX protobuf (truncated field data)");
            }

            return _message[_position++];
        }
    }

    private readonly record struct StringEntry(string Key, string Value);

    private sealed class ProbeBuilder
    {
        private readonly List<string> _externalData = [];
        private readonly List<OnnxExternalDataRef> _externalDataRefs = [];
        private readonly List<string> _inputs = [];
        private readonly Dictionary<string, int> _outputRanks = [with(StringComparer.Ordinal)];
        private readonly List<string> _outputs = [];

        public int IrVersion { get; set; }

        public int? OpsetVersion { get; set; }

        public Dictionary<string, string> Metadata { get; } = [with(StringComparer.Ordinal)];

        public void AddExternalData(string location)
        {
            if (!_externalData.Contains(location, StringComparer.Ordinal))
            {
                _externalData.Add(location);
            }
        }

        public void AddExternalDataRef(OnnxExternalDataRef reference) => _externalDataRefs.Add(reference);

        public void AddValueInfo(ReadOnlySpan<byte> message, bool isInput)
        {
            var reader = new ProtoReader(message);
            var name = "";
            int? rank = null;
            while (reader.TryTag(out var field, out var wireType))
            {
                switch (field, wireType)
                {
                    case (1, 2): // ValueInfoProto.name
                        name = reader.ReadString();
                        break;
                    case (2, 2): // ValueInfoProto.type
                        rank = TensorRank(reader.ReadBytes());
                        break;
                    default:
                        reader.Skip(wireType);
                        break;
                }
            }

            if (name.Length == 0)
            {
                return;
            }

            (isInput ? _inputs : _outputs).Add(name);
            if (!isInput && rank is not null)
            {
                _outputRanks[name] = rank.Value;
            }
        }

        public OnnxGraphProbe Build() => new(_externalData, _inputs, _outputs, IrVersion, OpsetVersion, _outputRanks, _externalDataRefs) { Metadata = Metadata };

        /// <summary>
        ///     #504: TypeProto.tensor_type (field 1) → Tensor.shape (field 2) → the dim count
        ///     of TensorShapeProto is the declared rank. Null for a sequence/map type (no tensor_type)
        ///     or an unranked tensor (tensor_type with no shape at all) — never a recursive walk, so no
        ///     depth guard is needed: nothing here follows a field back into another TypeProto.
        /// </summary>
        private static int? TensorRank(ReadOnlySpan<byte> typeMessage)
        {
            var reader = new ProtoReader(typeMessage);
            while (reader.TryTag(out var field, out var wireType))
            {
                if (field == 1 && wireType == 2)
                {
                    return TensorShapeRank(reader.ReadBytes());
                }

                reader.Skip(wireType);
            }

            return null;
        }

        private static int? TensorShapeRank(ReadOnlySpan<byte> tensorMessage)
        {
            var reader = new ProtoReader(tensorMessage);
            while (reader.TryTag(out var field, out var wireType))
            {
                if (field == 2 && wireType == 2) // TypeProto.Tensor.shape
                {
                    var shapeReader = new ProtoReader(reader.ReadBytes());
                    var dims = 0;
                    while (shapeReader.TryTag(out var shapeField, out var shapeWireType))
                    {
                        if (shapeField == 1 && shapeWireType == 2) // TensorShapeProto.dim, repeated
                        {
                            shapeReader.SkipBytes();
                            dims++;
                        }
                        else
                        {
                            shapeReader.Skip(shapeWireType);
                        }
                    }

                    return dims;
                }

                reader.Skip(wireType);
            }

            return null; // an unranked tensor: tensor_type with no shape field at all
        }
    }
}
