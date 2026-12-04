using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Modules;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EveBoardComputer.Tests;

public sealed class ReleaseAssemblyTests
{
    private static string[] ShippedAssemblies()
    {
        string[] assemblies = [typeof(BoardComputer).Assembly.Location, typeof(IOptionalModule).Assembly.Location];
#if WINDOWS
        assemblies = [.. assemblies, Path.Combine(AppContext.BaseDirectory, "eve-board-computer-mcp.exe")];
#endif
        return assemblies;
    }

    [Fact]
    public void ShippedAssembliesHaveNoScreenCaptureOrOcrReferences()
    {
        var captureMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BitBlt", "StretchBlt", "MaskBlt", "PlgBlt", "PrintWindow", "GetDC", "GetDCEx", "GetWindowDC",
            "GetPixel", "GetDIBits", "CopyFromScreen", "DuplicateOutput", "DuplicateOutput1", "AcquireNextFrame",
            "CGDisplayCreateImage", "CGDisplayCreateImageForRect", "CGWindowListCreateImage",
            "CGWindowListCreateImageFromArray", "CGDisplayStreamCreate", "CGDisplayStreamCreateWithDispatchQueue"
        };
        foreach (var path in ShippedAssemblies())
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var metadata = pe.GetMetadataReader();
            var assembly = Path.GetFileName(path);
            foreach (var handle in metadata.TypeReferences)
            {
                var type = metadata.GetTypeReference(handle);
                var ns = metadata.GetString(type.Namespace);
                var name = metadata.GetString(type.Name);
                Assert.False(ns is "Windows.Graphics.Capture" or "Windows.Media.Ocr" or "ScreenCaptureKit",
                    $"{assembly} references {ns}.{name}");
            }
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                var name = metadata.GetString(member.Name);
                Assert.False(captureMembers.Contains(name), $"{assembly} references {name}");
            }
            foreach (var handle in metadata.MethodDefinitions)
            {
                var import = metadata.GetMethodDefinition(handle).GetImport();
                if (import.Module.IsNil) continue;
                var entryPoint = metadata.GetString(import.Name);
                Assert.False(captureMembers.Contains(entryPoint), $"{assembly} imports {entryPoint}");
            }
        }
    }

    [Fact]
    public void ShippedAssembliesAndCatalogueDoNotExposeAbyss()
    {
        const string toolPrefix = "eve_abyss";
        const string section = "Abyss";
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        Assert.DoesNotContain(settings.RootElement.EnumerateObject(), property =>
            property.Name.Equals(section, StringComparison.OrdinalIgnoreCase)
            || property.Name.StartsWith(section + ":", StringComparison.OrdinalIgnoreCase));

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddDataServices(new DataPathOptions(Path.GetTempPath()));
        builder.AddEveCore().AddMcpSurface().AddRemoteBoardComputer();
        using var services = builder.Services.BuildServiceProvider();
        var catalogue = services.GetRequiredService<ToolCatalogue>();
        Assert.DoesNotContain(catalogue.Entries, entry => entry.Name.StartsWith(toolPrefix, StringComparison.OrdinalIgnoreCase));

        // Tool attributes store names as UTF-8. IL string literals use UTF-16 in the metadata heap.
        static string Literal(string value) => Encoding.Latin1.GetString(Encoding.Unicode.GetBytes(value));
        foreach (var path in ShippedAssemblies())
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var metadata = Encoding.Latin1.GetString(pe.GetMetadata().GetContent().AsSpan());
            Assert.False(metadata.Contains(toolPrefix, StringComparison.OrdinalIgnoreCase)
                || metadata.Contains(Literal(toolPrefix), StringComparison.OrdinalIgnoreCase), $"{path} contains a retired tool name.");
            // An exact section literal has an 11-byte heap entry: five UTF-16 characters plus the flag byte.
            Assert.False(metadata.Contains("\u000b" + Literal(section) + "\0", StringComparison.OrdinalIgnoreCase)
                || metadata.Contains(Literal(section + ":"), StringComparison.OrdinalIgnoreCase), $"{path} contains a retired configuration key.");
        }
    }
}
