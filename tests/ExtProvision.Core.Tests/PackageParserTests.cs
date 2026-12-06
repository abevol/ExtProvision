using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ExtProvision.Core.Parsers;
using Xunit;

namespace ExtProvision.Core.Tests;

public sealed class PackageParserTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ExtProvPkg_{Guid.NewGuid():N}");

    public PackageParserTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ParseCrx2_DerivesSha256ExtensionIdAndLocalizedName()
    {
        byte[] zipBytes = CreateExtensionZip("""
        {
          "manifest_version": 3,
          "name": "__MSG_extName__",
          "version": "2.1.0",
          "default_locale": "en"
        }
        """, extraLocaleJson: """{"extName":{"message":"Sample CRX2 Ext"}}""");

        byte[] fakePubKey = Encoding.ASCII.GetBytes("test-der-public-key-for-crx2");
        byte[] fakeSig = new byte[8];

        string path = Path.Combine(_tempDir, "test-v2.crx");
        using (var fs = File.Create(path))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(Encoding.ASCII.GetBytes("Cr24"));
            bw.Write((uint)2);
            bw.Write((uint)fakePubKey.Length);
            bw.Write((uint)fakeSig.Length);
            bw.Write(fakePubKey);
            bw.Write(fakeSig);
            bw.Write(zipBytes);
        }

        byte[] expectedHash = SHA256.HashData(fakePubKey);
        string expectedId = Encode16Bytes(expectedHash.AsSpan(0, 16));

        var parsed = PackageParser.Parse(path);
        Assert.Equal("crx", parsed.PackageKind);
        Assert.Equal(2, parsed.CrxFormatVersion);
        Assert.Equal(expectedId, parsed.ExtensionId);
        Assert.Equal("Sample CRX2 Ext", parsed.Name);
        Assert.Equal("2.1.0", parsed.Version);
    }

    [Fact]
    public void ParseCrx3_ExtractsSignedHeaderCrxId()
    {
        byte[] zipBytes = CreateExtensionZip("""
        {
          "manifest_version": 3,
          "name": "Sample CRX3 Ext",
          "version": "3.0.4"
        }
        """);

        byte[] rawCrxId16 = Enumerable.Range(0, 16).Select(i => (byte)((i << 4) | (15 - i))).ToArray();
        // Inner SignedData: field 1 (crx_id), wireType 2 -> tag = (1 << 3) | 2 = 0x0A, len = 16
        byte[] signedHeaderData = new byte[2 + 16];
        signedHeaderData[0] = 0x0A;
        signedHeaderData[1] = 0x10;
        Array.Copy(rawCrxId16, 0, signedHeaderData, 2, 16);

        // Outer CrxFileHeader: field 10000, wireType 2 -> tag = (10000 << 3) | 2 = 80002 = varint [0x82, 0xF1, 0x04]
        var headerMs = new MemoryStream();
        headerMs.Write(new byte[] { 0x82, 0xF1, 0x04 });
        headerMs.WriteByte((byte)signedHeaderData.Length);
        headerMs.Write(signedHeaderData);
        byte[] headerBytes = headerMs.ToArray();

        string path = Path.Combine(_tempDir, "test-v3.crx");
        using (var fs = File.Create(path))
        {
            fs.Write(Encoding.ASCII.GetBytes("Cr24"));
            Span<byte> u32 = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(u32, 3);
            fs.Write(u32);
            BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)headerBytes.Length);
            fs.Write(u32);
            fs.Write(headerBytes);
            fs.Write(zipBytes);
        }

        string expectedId = Encode16Bytes(rawCrxId16);
        var parsed = PackageParser.Parse(path);

        Assert.Equal(3, parsed.CrxFormatVersion);
        Assert.Equal(expectedId, parsed.ExtensionId);
        Assert.Equal("Sample CRX3 Ext", parsed.Name);
        Assert.Equal("3.0.4", parsed.Version);
    }

    [Fact]
    public void ParseXpi_DetectsSignedAndUnsignedPackages()
    {
        string signedPath = Path.Combine(_tempDir, "signed.xpi");
        File.WriteAllBytes(signedPath, CreateExtensionZip("""
        {
          "manifest_version": 2,
          "name": "Signed XPI",
          "version": "1.2.3",
          "browser_specific_settings": {
            "gecko": { "id": "signed-ext@example.org" }
          }
        }
        """, includeMozillaRsa: true));

        var signed = PackageParser.Parse(signedPath);
        Assert.Equal("xpi", signed.PackageKind);
        Assert.Equal("signed-ext@example.org", signed.ExtensionId);
        Assert.True(signed.IsAmoSigned);

        string unsignedPath = Path.Combine(_tempDir, "unsigned.xpi");
        File.WriteAllBytes(unsignedPath, CreateExtensionZip("""
        {
          "manifest_version": 2,
          "name": "Unsigned XPI",
          "version": "0.9.0",
          "applications": {
            "gecko": { "id": "{12345678-1234-1234-1234-1234567890ab}" }
          }
        }
        """, includeMozillaRsa: false));

        var unsigned = PackageParser.Parse(unsignedPath);
        Assert.Equal("{12345678-1234-1234-1234-1234567890ab}", unsigned.ExtensionId);
        Assert.False(unsigned.IsAmoSigned);
    }

    private static byte[] CreateExtensionZip(string manifestJson, string? extraLocaleJson = null, bool includeMozillaRsa = false)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var m = zip.CreateEntry("manifest.json");
            using (var sw = new StreamWriter(m.Open())) sw.Write(manifestJson);

            if (extraLocaleJson != null)
            {
                var l = zip.CreateEntry("_locales/en/messages.json");
                using var sw = new StreamWriter(l.Open());
                sw.Write(extraLocaleJson);
            }

            if (includeMozillaRsa)
            {
                var sig = zip.CreateEntry("META-INF/mozilla.rsa");
                using var bw = new BinaryWriter(sig.Open());
                bw.Write(new byte[] { 0x30, 0x82, 0x01, 0x00 });
            }
        }
        return ms.ToArray();
    }

    private static string Encode16Bytes(ReadOnlySpan<byte> bytes)
    {
        Span<char> chars = stackalloc char[32];
        for (int i = 0; i < 16; i++)
        {
            chars[i * 2] = (char)('a' + (bytes[i] >> 4));
            chars[i * 2 + 1] = (char)('a' + (bytes[i] & 0x0F));
        }
        return new string(chars);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
