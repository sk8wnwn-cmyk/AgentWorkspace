$ErrorActionPreference = 'Stop'
$effectPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../src/AgentWorkspace.Desktop/Effects'))
$source = Join-Path $effectPath 'HomeAurora.hlsl'
$output = Join-Path $effectPath 'HomeAurora.ps'

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class HomeShaderCompiler
{
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte[] source, UIntPtr size, string name, IntPtr defines,
        IntPtr include, string entry, string profile, uint flags, uint effectFlags,
        out IntPtr code, out IntPtr diagnostics);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr BufferPointer(IntPtr blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate UIntPtr BufferSize(IntPtr blob);

    public static byte[] Compile(byte[] source)
    {
        IntPtr code, diagnostics;
        int result = D3DCompile(source, (UIntPtr)source.Length, "HomeAurora.hlsl",
            IntPtr.Zero, IntPtr.Zero, "Main", "ps_3_0", 1u << 15, 0, out code, out diagnostics);
        try
        {
            if (result < 0)
                throw new InvalidOperationException(diagnostics == IntPtr.Zero
                    ? "D3DCompile failed: 0x" + result.ToString("X8")
                    : Encoding.UTF8.GetString(ReadBlob(diagnostics)).TrimEnd('\0'));
            return ReadBlob(code);
        }
        finally
        {
            if (code != IntPtr.Zero) Marshal.Release(code);
            if (diagnostics != IntPtr.Zero) Marshal.Release(diagnostics);
        }
    }

    private static byte[] ReadBlob(IntPtr blob)
    {
        IntPtr table = Marshal.ReadIntPtr(blob);
        var pointer = (BufferPointer)Marshal.GetDelegateForFunctionPointer(
            Marshal.ReadIntPtr(table, 3 * IntPtr.Size), typeof(BufferPointer));
        var size = (BufferSize)Marshal.GetDelegateForFunctionPointer(
            Marshal.ReadIntPtr(table, 4 * IntPtr.Size), typeof(BufferSize));
        var bytes = new byte[checked((int)size(blob).ToUInt64())];
        Marshal.Copy(pointer(blob), bytes, 0, bytes.Length);
        return bytes;
    }
}
'@

[IO.File]::WriteAllBytes($output, [HomeShaderCompiler]::Compile([IO.File]::ReadAllBytes($source)))
Get-FileHash -LiteralPath $output -Algorithm SHA256
