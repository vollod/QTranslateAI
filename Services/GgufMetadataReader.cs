using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace QTranslateAI.Services;

public sealed record GgufHeaderInfo(
    string Architecture,
    string ModelName,
    int ContextLength,
    int BlockCount,
    long FileSizeBytes,
    bool? HasAudioEncoder = null,
    bool? HasVisionEncoder = null);

public static class GgufMetadataReader
{
    private const uint GgufMagic = 0x46554747; // "GGUF" little-endian

    public static bool TryRead(string filePath, out GgufHeaderInfo info)
    {
        info = new GgufHeaderInfo(string.Empty, string.Empty, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        try
        {
            var fi = new FileInfo(filePath);
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            if (fs.Length < 24)
            {
                return false;
            }

            var magic = br.ReadUInt32();
            if (magic != GgufMagic)
            {
                return false;
            }

            var version = br.ReadUInt32();
            if (version < 2 || version > 4)
            {
                return false;
            }

            _ = br.ReadUInt64(); // tensorCount
            var kvCount = br.ReadUInt64();
            var limit = Math.Min(kvCount, 2048UL);

            var arch = string.Empty;
            var modelName = string.Empty;
            var llamaCtx = 0;
            var archCtx = 0;
            var llamaBlocks = 0;
            var archBlocks = 0;
            bool? hasAudioEncoder = null;
            bool? hasVisionEncoder = null;

            for (ulong i = 0; i < limit && fs.Position < fs.Length; i++)
            {
                var key = ReadGgufString(br);
                var valueType = br.ReadUInt32();
                var scalar = ReadOrSkipValue(br, fs, valueType);

                if (key.Equals("general.architecture", StringComparison.OrdinalIgnoreCase) && scalar is string sArch)
                {
                    arch = sArch;
                }
                else if (key.Equals("general.name", StringComparison.OrdinalIgnoreCase) && scalar is string sName)
                {
                    modelName = sName;
                }
                else if (key.Equals("llama.context_length", StringComparison.OrdinalIgnoreCase) && TryToInt(scalar, out var lCtx))
                {
                    llamaCtx = lCtx;
                }
                else if (key.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase) && TryToInt(scalar, out var aCtx))
                {
                    archCtx = aCtx;
                }
                else if (key.Equals("llama.block_count", StringComparison.OrdinalIgnoreCase) && TryToInt(scalar, out var lBlk))
                {
                    llamaBlocks = lBlk;
                }
                else if (key.EndsWith(".block_count", StringComparison.OrdinalIgnoreCase) && TryToInt(scalar, out var aBlk))
                {
                    archBlocks = aBlk;
                }
                else if (key.Equals("clip.has_audio_encoder", StringComparison.OrdinalIgnoreCase) && scalar is bool bAudio)
                {
                    hasAudioEncoder = bAudio;
                }
                else if (key.Equals("clip.has_vision_encoder", StringComparison.OrdinalIgnoreCase) && scalar is bool bVision)
                {
                    hasVisionEncoder = bVision;
                }
            }

            info = new GgufHeaderInfo(
                Architecture: arch,
                ModelName: modelName,
                ContextLength: llamaCtx > 0 ? llamaCtx : archCtx,
                BlockCount: llamaBlocks > 0 ? llamaBlocks : archBlocks,
                FileSizeBytes: fi.Length,
                HasAudioEncoder: hasAudioEncoder,
                HasVisionEncoder: hasVisionEncoder);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadGgufString(BinaryReader br)
    {
        var len = br.ReadUInt64();
        if (len == 0)
        {
            return string.Empty;
        }
        if (len > 1_048_576)
        {
            throw new InvalidDataException("GGUF string too large.");
        }

        var bytes = br.ReadBytes((int)len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static object? ReadOrSkipValue(BinaryReader br, FileStream fs, uint type)
    {
        switch (type)
        {
            case 0: return br.ReadByte();    // UINT8
            case 1: return br.ReadSByte();   // INT8
            case 2: return br.ReadUInt16();  // UINT16
            case 3: return br.ReadInt16();   // INT16
            case 4: return br.ReadUInt32();  // UINT32
            case 5: return br.ReadInt32();   // INT32
            case 6: return br.ReadSingle();  // FLOAT32
            case 7: return br.ReadByte() != 0; // BOOL
            case 8: return ReadGgufString(br); // STRING
            case 9: // ARRAY
            {
                var elemType = br.ReadUInt32();
                var count = br.ReadUInt64();
                SkipArray(br, fs, elemType, count);
                return null;
            }
            case 10: return br.ReadUInt64(); // UINT64
            case 11: return br.ReadInt64();  // INT64
            case 12: return br.ReadDouble(); // FLOAT64
            default:
                throw new InvalidDataException($"Unsupported GGUF metadata type {type}");
        }
    }

    private static void SkipArray(BinaryReader br, FileStream fs, uint elemType, ulong count)
    {
        var scalarSize = elemType switch
        {
            0 or 1 or 7 => 1L,
            2 or 3 => 2L,
            4 or 5 or 6 => 4L,
            10 or 11 or 12 => 8L,
            _ => -1L
        };

        if (scalarSize > 0)
        {
            var totalBytes = (long)count * scalarSize;
            fs.Seek(totalBytes, SeekOrigin.Current);
            return;
        }

        for (ulong i = 0; i < count && fs.Position < fs.Length; i++)
        {
            _ = ReadOrSkipValue(br, fs, elemType);
        }
    }

    private static bool TryToInt(object? value, out int result)
    {
        result = value switch
        {
            byte b => b,
            sbyte sb => sb,
            ushort us => us,
            short s => s,
            uint ui => ui > int.MaxValue ? int.MaxValue : (int)ui,
            int i => i,
            ulong ul => ul > int.MaxValue ? int.MaxValue : (int)ul,
            long l => l > int.MaxValue ? int.MaxValue : (int)l,
            _ => 0
        };
        return value is not null && result > 0;
    }
}