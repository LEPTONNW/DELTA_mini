using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DELTA_mini;

internal sealed class ResourceTelemetry
{
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint DxgiSoftwareAdapter = 2;
    private (ulong Idle, ulong Kernel, ulong User)? _previousCpu;

    internal double? ReadCpuPercent()
    {
        if (!GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user))
            return null;

        var previous = _previousCpu;
        _previousCpu = (idle.Value, kernel.Value, user.Value);
        if (previous is not { } last || idle.Value < last.Idle ||
            kernel.Value < last.Kernel || user.Value < last.User)
            return null;

        ulong elapsed = (kernel.Value - last.Kernel) + (user.Value - last.User);
        return elapsed == 0 ? null : Math.Clamp(100d * (1d - (idle.Value - last.Idle) / (double)elapsed), 0, 100);
    }

    internal static (ulong Used, ulong Total)? ReadPhysicalMemory()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory) || memory.AvailablePhysical > memory.TotalPhysical)
            return null;

        return (memory.TotalPhysical - memory.AvailablePhysical, memory.TotalPhysical);
    }

    internal static double Gib(ulong bytes) => bytes / (1024d * 1024 * 1024);

    internal static async Task<IReadOnlyList<GpuMemoryReading>> ReadGpuAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<GpuAdapter> adapters;
        try
        {
            adapters = EnumerateAdapters();
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException)
        {
            return [];
        }

        if (adapters.Count == 0)
            return [];

        string output = await ReadGpuUsageAsync(cancellationToken);
        var usage = ParseGpuUsage(output);
        return adapters.OrderByDescending(adapter => adapter.Dedicated).Select(adapter =>
        {
            var used = usage.GetValueOrDefault(adapter.Luid);
            return new GpuMemoryReading(adapter.Name, ShortGpuName(adapter.Name),
                FormatGpuMemory("D", used.Dedicated, adapter.Dedicated),
                FormatGpuMemory("S", used.Shared, adapter.Shared));
        }).ToArray();
    }

    private static string ShortGpuName(string name) =>
        Regex.Replace(name, @"^(?:NVIDIA (?:GeForce )?|AMD Radeon )| GPU$", "", RegexOptions.IgnoreCase);

    private static string FormatGpuMemory(string label, ulong? used, ulong capacity) =>
        $"{label} {(used is ulong bytes ? $"{Gib(bytes):0.0}" : "—")}/{Gib(capacity):0.0} GiB";

    private static Dictionary<string, (ulong? Dedicated, ulong? Shared)> ParseGpuUsage(string output)
    {
        var usage = new Dictionary<string, (ulong?, ulong?)>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = line.Split('|');
            if (fields.Length != 3 || !fields[0].StartsWith("luid_", StringComparison.OrdinalIgnoreCase) ||
                !ulong.TryParse(fields[1], out ulong dedicated) || !ulong.TryParse(fields[2], out ulong shared))
                continue;

            int physicalSuffix = fields[0].IndexOf("_phys", StringComparison.OrdinalIgnoreCase);
            string luid = physicalSuffix < 0 ? fields[0] : fields[0][..physicalSuffix];
            var prior = usage.GetValueOrDefault(luid);
            usage[luid] = ((prior.Item1 ?? 0) + dedicated, (prior.Item2 ?? 0) + shared);
        }
        return usage;
    }

    private static async Task<string> ReadGpuUsageAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Reuse DELTA's system-wide WDDM memory counters, including integrated GPUs.
        const string query = """
            Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory -ErrorAction Stop |
                ForEach-Object { '{0}|{1}|{2}' -f $_.Name, $_.DedicatedUsage, $_.SharedUsage }
            """;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command", query })
            info.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(info);
            if (process is null)
                return string.Empty;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
                await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token));
                return process.ExitCode == 0 ? await output : string.Empty;
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // The telemetry process may already have exited.
                }
                cancellationToken.ThrowIfCancellationRequested();
                return string.Empty;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return string.Empty;
        }
    }

    private static IReadOnlyList<GpuAdapter> EnumerateAdapters()
    {
        Guid interfaceId = typeof(IDxgiFactory1).GUID;
        Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref interfaceId, out IDxgiFactory1 factory));
        var adapters = new List<GpuAdapter>();
        try
        {
            for (uint index = 0; ; index++)
            {
                int result = factory.EnumAdapters1(index, out IDxgiAdapter1 adapter);
                if (result == DxgiErrorNotFound)
                    break;

                Marshal.ThrowExceptionForHR(result);
                try
                {
                    Marshal.ThrowExceptionForHR(adapter.GetDesc1(out DxgiAdapterDescription description));
                    if ((description.Flags & DxgiSoftwareAdapter) != 0)
                        continue;

                    string luid = $"luid_0x{unchecked((uint)description.AdapterLuid.HighPart):X8}_0x{description.AdapterLuid.LowPart:X8}";
                    adapters.Add(new GpuAdapter(description.Description.TrimEnd('\0'), luid,
                        description.DedicatedVideoMemory.ToUInt64(), description.SharedSystemMemory.ToUInt64()));
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
        return adapters;
    }

    private sealed record GpuAdapter(string Name, string Luid, ulong Dedicated, ulong Shared);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDxgiFactory1 factory);

    [ComImport]
    [Guid("770AAE78-F26F-4DBA-A829-253C83D1B387")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiFactory1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumAdapters(uint index, out IntPtr adapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr windowHandle, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr windowHandle);
        [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr description, out IntPtr swapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
        [PreserveSig] int EnumAdapters1(uint index, out IDxgiAdapter1 adapter);
    }

    [ComImport]
    [Guid("29038F61-3839-4626-91FD-086879011A05")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiAdapter1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
        [PreserveSig] int GetDesc(IntPtr description);
        [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long userModeDriverVersion);
        [PreserveSig] int GetDesc1(out DxgiAdapterDescription description);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSystemId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }
}

internal sealed record GpuMemoryReading(string Name, string Label, string Dedicated, string Shared);
