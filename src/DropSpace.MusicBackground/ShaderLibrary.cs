using System.Runtime.InteropServices;
using System.Text;

namespace DropSpace.Rendering;

// Bytecode can be shared across windows and device recovery. Device objects
// and user artwork remain owned by their renderer.
internal sealed class ShaderLibrary(string prefix, string sourceResource, string sourceName)
{
    private readonly Dictionary<(string Entry, string Profile), byte[]> _programs = [];
    private byte[]? _source;

    internal byte[] Vertex(string entry) => Get(entry, "vs_5_0");
    internal byte[] Pixel(string entry) => Get(entry, "ps_5_0");
    internal byte[] Compute(string entry) => Get(entry, "cs_5_0");

    private byte[] Get(string entry, string profile)
    {
        lock (_programs)
        {
            if (_programs.TryGetValue((entry, profile), out var cached)) return cached;
            var assembly = typeof(ShaderLibrary).Assembly;
            using var input = assembly.GetManifestResourceStream($"{prefix}.{entry}.cso");
            byte[] bytes;
            if (input is not null)
            {
                bytes = new byte[checked((int)input.Length)];
                input.ReadExactly(bytes);
            }
            else
            {
                // Lightweight development builds may lack the Windows SDK FXC.
                if (_source is null)
                {
                    using var source = assembly.GetManifestResourceStream(sourceResource)
                        ?? throw new FileNotFoundException(sourceResource);
                    using var reader = new StreamReader(source, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    _source = Encoding.UTF8.GetBytes(reader.ReadToEnd());
                }
                bytes = Compile(_source, entry, profile);
            }
            _programs.Add((entry, profile), bytes);
            return bytes;
        }
    }

    private byte[] Compile(byte[] source, string entry, string profile)
    {
        // The same strictness and optimization level as /Ges /O3 in the project.
        var result = D3DCompile(source, (nuint)source.Length, sourceName, 0, 0, entry, profile,
            0x800 | 0x8000, 0, out var code, out var errors);
        try
        {
            if (result < 0) throw new InvalidOperationException(errors != 0
                ? Encoding.UTF8.GetString(CopyBlob(errors)).TrimEnd('\0')
                : $"D3DCompile failed for {sourceName} ({entry}, 0x{result:X8}).");
            return CopyBlob(code);
        }
        finally
        {
            if (errors != 0) Marshal.Release(errors);
            if (code != 0) Marshal.Release(code);
        }
    }

    private static unsafe byte[] CopyBlob(nint blob)
    {
        var vtable = *(nint**)blob;
        var pointer = ((delegate* unmanaged[Stdcall]<nint, nint>)vtable[3])(blob);
        var length = ((delegate* unmanaged[Stdcall]<nint, nuint>)vtable[4])(blob);
        var bytes = new byte[checked((int)length)]; Marshal.Copy(pointer, bytes, 0, bytes.Length); return bytes;
    }
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)] private static extern int D3DCompile(
        byte[] source, nuint length, string name, nint defines, nint include, string entry, string target,
        uint flags, uint flags2, out nint code, out nint errors);
}
