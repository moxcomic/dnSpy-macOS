using System.Text;
using dnlib.DotNet;
using DnSpyMac.Engine.Protocol;

namespace DnSpyMac.Engine;

/// Reads embedded resources (metadata + decoded text) and raw byte slices (resource bytes or an
/// assembly's PE file) for the resource preview and hex viewer.
public sealed class ResourceService
{
    private readonly Workspace _ws;
    public ResourceService(Workspace ws) => _ws = ws;

    public ResourceResult? Resource(string? nodeId)
    {
        var r = ResolveResource(nodeId);
        if (r == null) return null;
        if (r is EmbeddedResource er)
        {
            try
            {
                var rd = er.CreateReader();
                long size = rd.Length;
                var prefix = rd.ReadBytes((int)Math.Min(size, 512));   // enough to sniff; don't materialize huge blobs
                var ct = SniffContentType(r.Name, prefix);
                string? text = null;
                if (ct == "text") { rd.Position = 0; text = DecodeText(rd.ReadBytes((int)Math.Min(size, 256 * 1024))); }
                return new ResourceResult(r.Name, r.ResourceType.ToString(), size, ct, text);
            }
            catch { return new ResourceResult(r.Name, r.ResourceType.ToString(), 0, "binary", null); }
        }
        return new ResourceResult(r.Name, r.ResourceType.ToString(), 0, "binary", null);
    }

    public BytesResult Bytes(string? nodeId, long offset, int length)
    {
        if (string.IsNullOrEmpty(nodeId)) return new BytesResult("", 0);
        string kind; int i; string rest;
        try { (kind, i, rest) = NodeId.Parse(nodeId); } catch { return new BytesResult("", 0); }
        if (i < 0 || i >= _ws.Modules.Count) return new BytesResult("", 0);

        if (kind == "res" && int.TryParse(rest, out var ri) && ResolveResourceAt(i, ri) is EmbeddedResource er)
        {
            var rd = er.CreateReader();
            long total = rd.Length;
            var (o, len) = Clamp(offset, length, total);
            rd.Position = (uint)o;
            return new BytesResult(Convert.ToBase64String(rd.ReadBytes((int)len)), total);
        }

        if (kind == "asm")
        {
            var path = _ws.Modules[i].Location;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return new BytesResult("", 0);
            long total = new FileInfo(path).Length;
            var (o, len) = Clamp(offset, length, total);
            var buf = new byte[len];
            using var fs = File.OpenRead(path);
            fs.Seek(o, SeekOrigin.Begin);
            var read = fs.Read(buf, 0, (int)len);
            if (read < len) Array.Resize(ref buf, read);
            return new BytesResult(Convert.ToBase64String(buf), total);
        }
        return new BytesResult("", 0);
    }

    private Resource? ResolveResource(string? nodeId)
    {
        if (string.IsNullOrEmpty(nodeId)) return null;
        try { var (kind, i, rest) = NodeId.Parse(nodeId);
              return kind == "res" && int.TryParse(rest, out var ri) ? ResolveResourceAt(i, ri) : null; }
        catch { return null; }
    }
    private Resource? ResolveResourceAt(int i, int ri)
    {
        if (i < 0 || i >= _ws.Modules.Count) return null;
        var res = _ws.Modules[i].Resources;
        return ri >= 0 && ri < res.Count ? res[ri] : null;
    }

    private static (long o, long len) Clamp(long offset, int length, long total)
    {
        if (offset < 0) offset = 0; if (offset > total) offset = total;
        long len = Math.Min(total - offset, Math.Max(0, length));
        return (offset, len);
    }

    private static string SniffContentType(string name, byte[] b)
    {
        var ext = Path.GetExtension(name ?? "").ToLowerInvariant();
        if (ext is ".txt" or ".xml" or ".json" or ".cs" or ".config" or ".htm" or ".html" or ".css" or ".md" or ".csv" or ".log" or ".resx")
            return "text";
        if (IsImage(b)) return "image";
        return LooksTextual(b) ? "text" : "binary";
    }
    private static bool IsImage(byte[] b)
        => (b.Length >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)  // PNG
        || (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)                   // JPEG
        || (b.Length >= 3 && b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46)                   // GIF
        || (b.Length >= 2 && b[0] == 0x42 && b[1] == 0x4D);                                  // BMP
    private static bool LooksTextual(byte[] b)
    {
        int n = Math.Min(b.Length, 512);
        if (n == 0) return true;
        int ctrl = 0;
        for (int k = 0; k < n; k++) { byte c = b[k]; if (c == 0) return false; if (c < 0x09 || (c > 0x0D && c < 0x20)) ctrl++; }
        return ctrl * 20 < n;   // < 5% control characters
    }
    private static string DecodeText(byte[] b) => new UTF8Encoding(false, false).GetString(b);   // caller caps the byte count
}
