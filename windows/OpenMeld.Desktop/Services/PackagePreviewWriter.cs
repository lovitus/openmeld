using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace OpenMeld.Desktop.Services;

public sealed record PackageSignerInfo(
    string SubjectSummary,
    string Sha256Fingerprint,
    string Md5Fingerprint);

/// <summary>
/// Binary APK2 (0x324B5041 = 843796545) preview payload writer for Windows Explorer IPreviewHandler / IThumbnailProvider
/// (--package-reader CLI sandbox mode).
/// </summary>
public sealed record PackagePreviewData(
    string Name,
    string Version,
    string Package,
    string PermissionsTitle,
    string PermissionsEmpty,
    string PermissionsMore,
    string DetailsTitle,
    string SignatureTitle,
    string SignatureEmpty,
    string SignerLabel,
    string Warnings,
    IReadOnlyList<(string Label, string Value)> Permissions,
    IReadOnlyList<(string Label, string Value)> Details,
    IReadOnlyList<PackageSignerInfo> Signers)
{
    public const int MagicApk2 = 0x324B5041; // 843796545 ("APK2" little-endian)

    public void Write(Stream stream, byte[]? iconPng)
    {
        byte[] image = iconPng ?? Array.Empty<byte>();
        using var writer = new BinaryWriter(stream, Encoding.Unicode, leaveOpen: true);

        void WriteUtf16Prefixed(string? value)
        {
            byte[] utf16 = Encoding.Unicode.GetBytes(value ?? "");
            writer.Write(utf16.Length);
            writer.Write(utf16);
        }

        writer.Write(MagicApk2);
        WriteUtf16Prefixed(Name);
        WriteUtf16Prefixed(Version);
        WriteUtf16Prefixed(Package);

        writer.Write(image.Length);
        if (image.Length > 0)
        {
            writer.Write(image);
        }

        string[] headers =
        {
            PermissionsTitle,
            PermissionsEmpty,
            PermissionsMore,
            DetailsTitle,
            SignatureTitle,
            SignatureEmpty,
            SignerLabel,
            Warnings
        };
        foreach (string h in headers)
        {
            WriteUtf16Prefixed(h);
        }

        foreach (var pairList in new[] { Permissions, Details })
        {
            writer.Write(pairList.Count);
            foreach (var (label, val) in pairList)
            {
                WriteUtf16Prefixed(label);
                WriteUtf16Prefixed(val);
            }
        }

        writer.Write(Signers.Count);
        foreach (PackageSignerInfo signer in Signers)
        {
            WriteUtf16Prefixed(signer.SubjectSummary);
            WriteUtf16Prefixed(signer.Sha256Fingerprint);
            WriteUtf16Prefixed(signer.Md5Fingerprint);
        }
    }
}

public static class PackageReaderCli
{
    /// <summary>
    /// Executes: OpenMeld.exe --package-reader &lt;inputPath&gt; &lt;resultPath&gt; [locale] [originalFileName]
    /// </summary>
    public static int Run(string[] args)
    {
        if (args.Length < 2) return 2;
        string inputPath = args[0];
        string resultPath = args[1];
        string locale = args.Length >= 3 ? args[2] : CultureInfo.CurrentUICulture.Name;
        string originalName = args.Length >= 4 ? Path.GetFileName(args[3]) : Path.GetFileName(inputPath);

        if (!File.Exists(inputPath)) return 1;

        try
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(locale))
                {
                    var ci = CultureInfo.GetCultureInfo(locale);
                    CultureInfo.CurrentCulture = ci;
                    CultureInfo.CurrentUICulture = ci;
                }
            }
            catch { }

            bool isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

            // If inputPath has no extension (temp stream dump), sniff AndroidManifest.xml inside ZIP
            string workingPath = inputPath;
            string? movedTempPath = null;
            if (string.IsNullOrEmpty(Path.GetExtension(inputPath)))
            {
                bool hasRootManifest = false;
                try
                {
                    using var z = ZipFile.OpenRead(inputPath);
                    hasRootManifest = z.Entries.Any(e => e.FullName.Equals("AndroidManifest.xml", StringComparison.OrdinalIgnoreCase));
                }
                catch { }
                string origExt = Path.GetExtension(originalName).ToLowerInvariant();
                string inferredExt = hasRootManifest
                    ? ".apk"
                    : (origExt is ".xapk" or ".apkm" ? origExt : ".apks");
                movedTempPath = inputPath + inferredExt;
                try
                {
                    File.Copy(inputPath, movedTempPath, overwrite: true);
                    workingPath = movedTempPath;
                }
                catch
                {
                    movedTempPath = null;
                }
            }

            try
            {
                JsonNode? inspected = null;
                try { inspected = MeldClientController.Instance.InspectPackage(workingPath); } catch { }
                var data = inspected?["data"];
                var probe = ProbeZipMetadata(workingPath);

                var fi = new FileInfo(workingPath);
                string pkg = data?["package_name"]?.GetValue<string>() ?? "unknown.package";
                string appLabel = data?["app_label"]?.GetValue<string>()
                    ?? (!string.IsNullOrWhiteSpace(originalName) ? Path.GetFileNameWithoutExtension(originalName) : pkg);
                string verRaw = data?["version_name"]?.GetValue<string>() ?? "";
                string version = !string.IsNullOrEmpty(verRaw) && !verRaw.StartsWith('v') ? "v" + verRaw : verRaw;
                string fmt = (data?["container_format"]?.GetValue<string>() ?? Path.GetExtension(workingPath).TrimStart('.')).ToUpperInvariant();
                string minSdk = (data?["min_sdk"]?.GetValue<int>() ?? 21).ToString(CultureInfo.InvariantCulture);
                string targetSdk = (data?["target_sdk"]?.GetValue<int>() ?? 34).ToString(CultureInfo.InvariantCulture);

                var abis = data?["supported_abis"]?.AsArray()
                    .Select(x => x?.GetValue<string>() ?? "")
                    .Where(s => s.Length > 0)
                    .ToList() ?? probe.Abis;
                bool? page16Kb = data?["supports_16kb"]?.GetValue<bool>()
                    ?? data?["supports_16kb_pages"]?.GetValue<bool>()
                    ?? probe.Supports16KbPages;

                byte[] iconPng = probe.IconPngBytes;
                if (iconPng.Length == 0 && !string.IsNullOrEmpty(data?["icon_png_b64"]?.GetValue<string>()))
                {
                    try { iconPng = Convert.FromBase64String(data!["icon_png_b64"]!.GetValue<string>()); } catch { }
                }

                var permissions = new List<(string Label, string Value)>();
                int totalPermCount = 0;
                if (data?["permissions"] is JsonArray permArr)
                {
                    totalPermCount = permArr.Count;
                    foreach (var p in permArr.Take(80))
                    {
                        string pVal = p?["name"]?.GetValue<string>() ?? "";
                        if (string.IsNullOrEmpty(pVal)) continue;
                        string pLabel = p?["description_zh"]?.GetValue<string>()
                            ?? pVal.Split('.').LastOrDefault()
                            ?? pVal;
                        permissions.Add((pLabel, pVal));
                    }
                }

                var details = new List<(string Label, string Value)>
                {
                    (isZh ? "文件名" : "File", !string.IsNullOrEmpty(originalName) ? originalName : Path.GetFileName(workingPath)),
                    (isZh ? "文件大小" : "Size", $"{fi.Length / (1024.0 * 1024.0):F2} MB"),
                    (isZh ? "包类型" : "Type", string.IsNullOrEmpty(fmt) ? "APK" : fmt),
                    ("Min SDK", minSdk),
                    ("Target SDK", targetSdk),
                    (isZh ? "16 KB 页对齐" : "16 KB Pages", page16Kb == false ? (isZh ? "否" : "No") : (isZh ? "是" : "Yes")),
                    ("ABI", abis.Count == 0 ? (isZh ? "无原生库 (Pure DEX)" : "Universal (Pure DEX)") : string.Join(", ", abis)),
                    ("Splits", Math.Max(1, probe.SplitCount).ToString(CultureInfo.InvariantCulture))
                };
                if (probe.ObbCount > 0)
                {
                    details.Add(("OBB", probe.ObbCount.ToString(CultureInfo.InvariantCulture)));
                }

                string sha256 = data?["sha256_fingerprint"]?.GetValue<string>()
                    ?? data?["signature_sha256"]?.GetValue<string>()
                    ?? "";
                string md5 = data?["md5_fingerprint"]?.GetValue<string>()
                    ?? data?["signature_md5"]?.GetValue<string>()
                    ?? "";
                string subject = data?["signer_subject"]?.GetValue<string>()
                    ?? (isZh ? "APK 签名证书" : "APK Certificate");

                var signers = new List<PackageSignerInfo>();
                if (!string.IsNullOrEmpty(sha256) || !string.IsNullOrEmpty(md5))
                {
                    signers.Add(new PackageSignerInfo(subject, sha256, md5));
                }

                var preview = new PackagePreviewData(
                    Name: appLabel,
                    Version: version,
                    Package: pkg,
                    PermissionsTitle: isZh ? "应用权限" : "Permissions",
                    PermissionsEmpty: isZh ? "无特殊权限声明" : "No permissions requested",
                    PermissionsMore: totalPermCount > 80 ? $"+{totalPermCount - 80}" : "",
                    DetailsTitle: isZh ? "包详情" : "Details",
                    SignatureTitle: isZh ? "签名证书" : "Signature",
                    SignatureEmpty: isZh ? "未检测到签名信息" : "Unsigned",
                    SignerLabel: isZh ? "签署者" : "Signer",
                    Warnings: page16Kb == false ? (isZh ? "包含未按 16 KB 页对齐的原生库" : "Contains 4 KB-aligned native libraries") : "",
                    Permissions: permissions,
                    Details: details,
                    Signers: signers);

                string? outDir = Path.GetDirectoryName(resultPath);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                using var outFs = File.Create(resultPath);
                preview.Write(outFs, iconPng);
                return 0;
            }
            finally
            {
                if (movedTempPath != null && File.Exists(movedTempPath))
                {
                    try { File.Delete(movedTempPath); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private sealed record ZipProbe(bool? Supports16KbPages, List<string> Abis, int SplitCount, int ObbCount, byte[] IconPngBytes);

    private static ZipProbe ProbeZipMetadata(string path)
    {
        var abis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool sawSo = false;
        bool all16Kb = true;
        int splits = 0;
        int obbs = 0;
        byte[] iconBytes = Array.Empty<byte>();

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

            void Scan(ZipArchive archive, int depth)
            {
                foreach (var entry in archive.Entries)
                {
                    string name = entry.FullName.Replace('\\', '/');
                    string lower = name.ToLowerInvariant();
                    if (lower.EndsWith(".obb", StringComparison.Ordinal))
                    {
                        obbs++;
                    }
                    else if (depth == 0 && lower.EndsWith(".apk", StringComparison.Ordinal))
                    {
                        splits++;
                        if (entry.Length is > 0 and < 250 * 1024 * 1024)
                        {
                            try
                            {
                                using var ns = entry.Open();
                                using var nz = new ZipArchive(ns, ZipArchiveMode.Read);
                                Scan(nz, depth + 1);
                            }
                            catch { }
                        }
                    }
                    else if (lower.StartsWith("lib/", StringComparison.Ordinal) && lower.EndsWith(".so", StringComparison.Ordinal))
                    {
                        string[] segs = name.Split('/');
                        if (segs.Length >= 3) abis.Add(segs[1]);
                        sawSo = true;
                        if (all16Kb && !IsElf16KbAligned(entry)) all16Kb = false;
                    }
                    else if (iconBytes.Length == 0
                             && entry.Length is > 64 and < 2 * 1024 * 1024
                             && (lower == "icon.png" || (lower.Contains("ic_launcher") && lower.EndsWith(".png", StringComparison.Ordinal))))
                    {
                        try
                        {
                            using var es = entry.Open();
                            using var ms = new MemoryStream();
                            es.CopyTo(ms);
                            iconBytes = ms.ToArray();
                        }
                        catch { }
                    }
                }
            }

            Scan(zip, 0);
        }
        catch { }

        return new ZipProbe(sawSo ? all16Kb : null, abis.OrderBy(x => x).ToList(), splits, obbs, iconBytes);
    }

    private static bool IsElf16KbAligned(ZipArchiveEntry entry)
    {
        try
        {
            using var s = entry.Open();
            Span<byte> buf = stackalloc byte[2048];
            int read = 0;
            while (read < buf.Length)
            {
                int n = s.Read(buf[read..]);
                if (n <= 0) break;
                read += n;
            }
            if (read < 64 || buf[0] != 0x7F || buf[1] != (byte)'E' || buf[2] != (byte)'L' || buf[3] != (byte)'F' || buf[5] != 1)
            {
                return true;
            }
            if (buf[4] == 2)
            {
                ulong phOff = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(32, 8));
                ushort phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(54, 2));
                ushort phNum = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(56, 2));
                if (phEntSize < 56) return true;
                for (int i = 0; i < Math.Min((int)phNum, 16); i++)
                {
                    int off = (int)phOff + i * phEntSize;
                    if (off + 56 > read) break;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(off, 4)) == 1u)
                    {
                        ulong align = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(off + 48, 8));
                        if (align > 0 && align < 0x4000UL) return false;
                    }
                }
            }
            return true;
        }
        catch
        {
            return true;
        }
    }
}
