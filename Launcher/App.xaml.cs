using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;

namespace DHN.Launcher;

public partial class App : Application
{
    // Must run before any type from an embedded library (WebView2, System.Text.Json) is touched.
    static App() => AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedAssembly;

    protected override void OnStartup(StartupEventArgs e)
    {
        // .NET Framework allows only two parallel connections per host by default.
        System.Net.ServicePointManager.DefaultConnectionLimit = 16;
        PrepareWebView2Loader();
        base.OnStartup(e);
    }

    private static byte[]? ReadEmbedded(string fileName)
    {
        using var stream = typeof(App).Assembly.GetManifestResourceStream("dhn.embedded." + fileName.ToLowerInvariant() + ".gz");
        if (stream == null) return null;
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        gzip.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static readonly Dictionary<string, Assembly> Loaded = new(StringComparer.OrdinalIgnoreCase);

    // Serves every embedded library by simple name, whatever version is requested. This replaces
    // the binding redirects that a separate .config file would otherwise have to provide.
    private static Assembly? ResolveEmbeddedAssembly(object? sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name ?? "";
        lock (Loaded)
        {
            if (Loaded.TryGetValue(name, out var existing)) return existing;
            var bytes = ReadEmbedded(name + ".dll");
            if (bytes == null) return null;
            var assembly = Assembly.Load(bytes);
            Loaded[name] = assembly;
            return assembly;
        }
    }

    // WebView2 needs its small native loader as a real file. It is unpacked once per version.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PrepareWebView2Loader()
    {
        var bytes = ReadEmbedded("WebView2Loader.dll") ?? throw new FileNotFoundException(L.T("WebView2Loader fehlt in der EXE.", "WebView2Loader is missing from the EXE."));
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DHN Loadout", "runtime",
            Compat.ToHex(Compat.Sha256(bytes)).Substring(0, 16));
        string path = Path.Combine(folder, "WebView2Loader.dll");
        if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(bytes))
        {
            Directory.CreateDirectory(folder);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            Compat.MoveOverwrite(temporary, path);
        }
        Microsoft.Web.WebView2.Core.CoreWebView2Environment.SetLoaderDllFolderPath(folder);
    }
}
