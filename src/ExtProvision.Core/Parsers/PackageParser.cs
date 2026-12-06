using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ExtProvision.Core.Models;

namespace ExtProvision.Core.Parsers;

/// <summary>
/// 本地 .crx（兼容 CRX2 / CRX3）与 .xpi 离线扩展包解析器。
/// </summary>
public static class PackageParser
{
    private static readonly byte[] CrxMagic = { (byte)'C', (byte)'r', (byte)'2', (byte)'4' };

    /// <summary>
    /// 解析本地 .crx 或 .xpi 安装包。
    /// </summary>
    public static ParsedPackage Parse(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("找不到指定的扩展安装包。", filePath);
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".crx" => ParseCrx(filePath),
            ".xpi" => ParseXpi(filePath),
            _ => throw new NotSupportedException($"不支持的安装包格式：{ext}，仅支持 .crx 与 .xpi。")
        };
    }

    /// <summary>
    /// 计算文件 SHA-256 十六进制小写摘要。
    /// </summary>
    public static string ComputeFileSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static ParsedPackage ParseCrx(string filePath)
    {
        byte[] allBytes = File.ReadAllBytes(filePath);
        if (allBytes.Length < 12 || !allBytes.AsSpan(0, 4).SequenceEqual(CrxMagic))
        {
            throw new InvalidDataException("无效的 CRX 文件头（缺少 Cr24 魔数）。");
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(allBytes.AsSpan(4, 4));
        string extensionId;
        int zipOffset;

        if (version == 2)
        {
            if (allBytes.Length < 16)
            {
                throw new InvalidDataException("CRX2 文件长度不足。");
            }

            uint pubKeyLen = BinaryPrimitives.ReadUInt32LittleEndian(allBytes.AsSpan(8, 4));
            uint sigLen = BinaryPrimitives.ReadUInt32LittleEndian(allBytes.AsSpan(12, 4));
            zipOffset = checked((int)(16 + pubKeyLen + sigLen));
            if (zipOffset > allBytes.Length || pubKeyLen == 0)
            {
                throw new InvalidDataException("CRX2 公钥或签名偏移无效。");
            }

            ReadOnlySpan<byte> pubKey = allBytes.AsSpan(16, (int)pubKeyLen);
            extensionId = DeriveChromiumIdFromPublicKey(pubKey);
        }
        else if (version == 3)
        {
            uint headerLen = BinaryPrimitives.ReadUInt32LittleEndian(allBytes.AsSpan(8, 4));
            zipOffset = checked((int)(12 + headerLen));
            if (zipOffset > allBytes.Length)
            {
                throw new InvalidDataException("CRX3 头部长度超出文件范围。");
            }

            ReadOnlySpan<byte> headerBytes = allBytes.AsSpan(12, (int)headerLen);
            extensionId = ExtractCrx3Id(headerBytes);
        }
        else
        {
            throw new NotSupportedException($"不支持的 CRX 格式版本：v{version}。");
        }

        using var zipStream = new MemoryStream(allBytes, zipOffset, allBytes.Length - zipOffset, writable: false);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var (name, manifestVersion, defaultLocale) = ReadManifestFields(archive, isFirefox: false, out _);

        return new ParsedPackage
        {
            FilePath = Path.GetFullPath(filePath),
            PackageKind = "crx",
            ExtensionId = extensionId,
            Name = name,
            Version = manifestVersion,
            Sha256 = Convert.ToHexString(SHA256.HashData(allBytes)).ToLowerInvariant(),
            CrxFormatVersion = (int)version,
            DefaultLocale = defaultLocale
        };
    }

    private static ParsedPackage ParseXpi(string filePath)
    {
        byte[] allBytes = File.ReadAllBytes(filePath);
        using var zipStream = new MemoryStream(allBytes, writable: false);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

        var (name, manifestVersion, defaultLocale) = ReadManifestFields(archive, isFirefox: true, out string? geckoId);
        if (string.IsNullOrWhiteSpace(geckoId))
        {
            throw new InvalidDataException("XPI 的 manifest.json 中缺少 browser_specific_settings.gecko.id 或 applications.gecko.id。");
        }

        bool isSigned = archive.GetEntry("META-INF/mozilla.rsa") != null;

        return new ParsedPackage
        {
            FilePath = Path.GetFullPath(filePath),
            PackageKind = "xpi",
            ExtensionId = geckoId,
            Name = name,
            Version = manifestVersion,
            Sha256 = Convert.ToHexString(SHA256.HashData(allBytes)).ToLowerInvariant(),
            IsAmoSigned = isSigned,
            DefaultLocale = defaultLocale
        };
    }

    private static (string Name, string Version, string? DefaultLocale) ReadManifestFields(
        ZipArchive archive,
        bool isFirefox,
        out string? geckoId)
    {
        geckoId = null;
        var manifestEntry = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("扩展包内缺少 manifest.json。");

        using var stream = manifestEntry.Open();
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        string name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
        string version = root.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? string.Empty : string.Empty;
        string? defaultLocale = root.TryGetProperty("default_locale", out var lEl) ? lEl.GetString() : null;

        if (name.StartsWith("__MSG_", StringComparison.Ordinal) && name.EndsWith("__", StringComparison.Ordinal))
        {
            name = ResolveLocaleMessage(archive, defaultLocale, name) ?? name;
        }

        if (isFirefox)
        {
            if (root.TryGetProperty("browser_specific_settings", out var bss) &&
                bss.TryGetProperty("gecko", out var gecko) &&
                gecko.TryGetProperty("id", out var idEl))
            {
                geckoId = idEl.GetString();
            }
            else if (root.TryGetProperty("applications", out var apps) &&
                     apps.TryGetProperty("gecko", out var appGecko) &&
                     appGecko.TryGetProperty("id", out var appIdEl))
            {
                geckoId = appIdEl.GetString();
            }
        }

        return (name, version, defaultLocale);
    }

    private static string? ResolveLocaleMessage(ZipArchive archive, string? defaultLocale, string rawToken)
    {
        string key = rawToken[6..^2];
        var locales = new List<string>();
        if (!string.IsNullOrWhiteSpace(defaultLocale))
        {
            locales.Add(defaultLocale);
        }
        locales.Add("zh_CN");
        locales.Add("en");

        foreach (var locale in locales.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var entry = archive.GetEntry($"_locales/{locale}/messages.json");
            if (entry == null)
            {
                continue;
            }

            using var stream = entry.Open();
            using var doc = JsonDocument.Parse(stream);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.TryGetProperty("message", out var msgEl))
                {
                    return msgEl.GetString();
                }
            }
        }

        return null;
    }

    private static string DeriveChromiumIdFromPublicKey(ReadOnlySpan<byte> derPublicKey)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(derPublicKey, hash);
        return EncodeFirst16BytesAsChromiumId(hash[..16]);
    }

    /// <summary>
    /// 从 CRX3 CrxFileHeader Protobuf 字节流中提取扩展 ID：
    /// 优先取 field 10000 (signed_header_data) -> field 1 (crx_id, 16 字节)；
    /// 若缺失则回退取 field 2 (sha256_with_rsa) -> field 1 (public_key) 计算 SHA-256。
    /// </summary>
    private static string ExtractCrx3Id(ReadOnlySpan<byte> headerBytes)
    {
        byte[]? fallbackRsaPublicKey = null;

        int pos = 0;
        while (pos < headerBytes.Length)
        {
            ulong tag = ReadVarint(headerBytes, ref pos);
            int fieldNumber = (int)(tag >> 3);
            int wireType = (int)(tag & 0x7);

            if (wireType == 2)
            {
                int len = checked((int)ReadVarint(headerBytes, ref pos));
                if (pos + len > headerBytes.Length)
                {
                    throw new InvalidDataException("CRX3 Protobuf 长度越界。");
                }

                ReadOnlySpan<byte> payload = headerBytes.Slice(pos, len);
                pos += len;

                if (fieldNumber == 10000)
                {
                    var crxId = TryExtractSignedHeaderCrxId(payload);
                    if (crxId != null)
                    {
                        return crxId;
                    }
                }
                else if (fieldNumber == 2 && fallbackRsaPublicKey == null)
                {
                    fallbackRsaPublicKey = TryExtractFirstLengthDelimitedField(payload, targetFieldNumber: 1);
                }
            }
            else
            {
                SkipWireField(headerBytes, ref pos, wireType);
            }
        }

        if (fallbackRsaPublicKey != null)
        {
            return DeriveChromiumIdFromPublicKey(fallbackRsaPublicKey);
        }

        throw new InvalidDataException("CRX3 头部中未能解析出 crx_id 或签名公钥。");
    }

    private static string? TryExtractSignedHeaderCrxId(ReadOnlySpan<byte> signedHeaderBytes)
    {
        var crxIdBytes = TryExtractFirstLengthDelimitedField(signedHeaderBytes, targetFieldNumber: 1);
        if (crxIdBytes is { Length: 16 })
        {
            return EncodeFirst16BytesAsChromiumId(crxIdBytes);
        }
        return null;
    }

    private static byte[]? TryExtractFirstLengthDelimitedField(ReadOnlySpan<byte> messageBytes, int targetFieldNumber)
    {
        int pos = 0;
        while (pos < messageBytes.Length)
        {
            ulong tag = ReadVarint(messageBytes, ref pos);
            int fieldNumber = (int)(tag >> 3);
            int wireType = (int)(tag & 0x7);

            if (wireType == 2)
            {
                int len = checked((int)ReadVarint(messageBytes, ref pos));
                if (pos + len > messageBytes.Length)
                {
                    return null;
                }

                if (fieldNumber == targetFieldNumber)
                {
                    return messageBytes.Slice(pos, len).ToArray();
                }

                pos += len;
            }
            else
            {
                SkipWireField(messageBytes, ref pos, wireType);
            }
        }

        return null;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
            if (shift > 63)
            {
                throw new InvalidDataException("CRX3 Protobuf varint 格式无效。");
            }
        }
        throw new InvalidDataException("CRX3 Protobuf 数据意外截断。");
    }

    private static void SkipWireField(ReadOnlySpan<byte> data, ref int pos, int wireType)
    {
        switch (wireType)
        {
            case 0:
                ReadVarint(data, ref pos);
                break;
            case 1:
                pos += 8;
                break;
            case 2:
                int len = checked((int)ReadVarint(data, ref pos));
                pos += len;
                break;
            case 5:
                pos += 4;
                break;
            default:
                throw new InvalidDataException($"不支持的 Protobuf wire type：{wireType}。");
        }
    }

    private static string EncodeFirst16BytesAsChromiumId(ReadOnlySpan<byte> bytes16)
    {
        Span<char> chars = stackalloc char[32];
        for (int i = 0; i < 16; i++)
        {
            byte b = bytes16[i];
            chars[i * 2] = (char)('a' + (b >> 4));
            chars[i * 2 + 1] = (char)('a' + (b & 0x0F));
        }
        return new string(chars);
    }
}
