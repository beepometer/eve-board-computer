using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using EveBoardComputer.Computer;
using EveBoardComputer.Modules;

namespace EveBoardComputer.Tests;

public sealed class ReleaseAssemblyTests
{
    [Fact]
    public void ShippedAssembliesHaveNoScreenCaptureOrOcrReferences()
    {
        string[] assemblies = [typeof(BoardComputer).Assembly.Location, typeof(IOptionalModule).Assembly.Location];
#if WINDOWS
        assemblies = [.. assemblies, Path.Combine(AppContext.BaseDirectory, "eve-board-computer-mcp.exe")];
#endif
        var captureMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BitBlt", "StretchBlt", "MaskBlt", "PlgBlt", "PrintWindow", "GetDC", "GetDCEx", "GetWindowDC",
            "GetPixel", "GetDIBits", "CopyFromScreen", "DuplicateOutput", "DuplicateOutput1", "AcquireNextFrame",
            "CGDisplayCreateImage", "CGDisplayCreateImageForRect", "CGWindowListCreateImage",
            "CGWindowListCreateImageFromArray", "CGDisplayStreamCreate", "CGDisplayStreamCreateWithDispatchQueue"
        };
        foreach (var path in assemblies)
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
}
