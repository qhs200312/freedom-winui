using Microsoft.Win32.SafeHandles;
using System.ComponentModel;

namespace ServiceLib.Services.Privacy;

public interface IUdpBlockSession : IDisposable
{
    IReadOnlyCollection<string> Applications { get; }
    void AddApplications(IEnumerable<string> executablePaths);
}

/// <summary>Non-persistent UDP blocks owned by one Windows Filtering Platform session.</summary>
[SupportedOSPlatform("windows")]
public sealed class WfpUdpBlockSession : IUdpBlockSession
{
    private readonly EngineHandle _engine;
    private readonly Guid _subLayer = Guid.NewGuid();
    private readonly HashSet<string> _applications = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyCollection<string> Applications => _applications;

    public WfpUdpBlockSession()
    {
        var session = new Session
        {
            Key = Guid.NewGuid(),
            Display = new() { Name = "freedom temporary UDP protection" },
            Flags = 1 // FWPM_SESSION_FLAG_DYNAMIC: Windows removes filters when this handle closes.
        };
        Check(Native.FwpmEngineOpen0(null, 10, 0, ref session, out _engine), "Open WFP session");
        try
        {
            var layer = new SubLayer
            {
                Key = _subLayer, Display = new() { Name = "freedom UDP fallback" }, Weight = ushort.MaxValue
            };
            Check(Native.FwpmSubLayerAdd0(_engine, ref layer, 0), "Add WFP sublayer");
        }
        catch
        {
            _engine.Dispose();
            throw;
        }
    }

    public void AddApplications(IEnumerable<string> executablePaths)
    {
        ObjectDisposedException.ThrowIf(_engine.IsClosed, this);
        var requested = executablePaths.ToArray();
        foreach (var path in requested)
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new FileNotFoundException("UDP protection requires an existing executable.", path);
        var pending = requested.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => !_applications.Contains(path)).ToArray();
        if (pending.Length == 0) return;

        Check(Native.FwpmTransactionBegin0(_engine, 0), "Begin WFP transaction");
        try
        {
            foreach (var path in pending)
            {
                Check(Native.FwpmGetAppIdFromFileName0(path, out var appId), "Resolve WFP application");
                try
                {
                    AddFilter(path, appId, new("c38d57d1-05a7-4c33-904f-7fbceee60e82"));
                    AddFilter(path, appId, new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"));
                }
                finally { Native.FwpmFreeMemory0(ref appId); }
            }
            Check(Native.FwpmTransactionCommit0(_engine), "Commit WFP filters");
            _applications.UnionWith(pending);
        }
        catch
        {
            Native.FwpmTransactionAbort0(_engine);
            throw;
        }
    }

    private void AddFilter(string path, nint appId, Guid layer)
    {
        var conditions = new[]
        {
            new Condition
            {
                Key = new("d78e1e87-8644-4ea5-9437-d809ecefc971"), Match = 0,
                Value = new() { Type = 12, Data = new() { Pointer = appId } }
            },
            new Condition
            {
                Key = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"), Match = 0,
                Value = new() { Type = 1, Data = new() { Uint8 = 17 } }
            }
        };
        var size = Marshal.SizeOf<Condition>();
        var buffer = Marshal.AllocHGlobal(size * conditions.Length);
        try
        {
            for (var index = 0; index < conditions.Length; index++)
                Marshal.StructureToPtr(conditions[index], buffer + index * size, false);
            var filter = new Filter
            {
                Key = Guid.NewGuid(),
                Display = new() { Name = $"freedom UDP block: {Path.GetFileName(path)}" },
                Layer = layer, SubLayer = _subLayer,
                Weight = new() { Type = 1, Data = new() { Uint8 = 15 } },
                ConditionCount = (uint)conditions.Length, Conditions = buffer,
                Action = new() { Type = 0x1001 } // FWP_ACTION_BLOCK; only IP protocol 17 matches.
            };
            Check(Native.FwpmFilterAdd0(_engine, ref filter, 0, out _), "Add WFP UDP filter");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        _engine.Dispose();
        _applications.Clear();
    }

    private static void Check(uint result, string operation)
    {
        if (result != 0)
            throw new Win32Exception(unchecked((int)result), $"{operation} failed (0x{result:X8}).");
    }

    // Layouts match the Windows SDK fwpmtypes.h/fwptypes.h, including pointer-sized unions.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayData { public string? Name; public string? Description; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public uint Size; public nint Data; }

    [StructLayout(LayoutKind.Explicit)]
    private struct ValueUnion
    {
        [FieldOffset(0)] public nint Pointer;
        [FieldOffset(0)] public byte Uint8;
        [FieldOffset(0)] public uint Uint32;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Value { public uint Type; public ValueUnion Data; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Condition { public Guid Key; public uint Match; public Value Value; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActionData { public uint Type; public Guid Key; }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct ContextUnion { [FieldOffset(0)] public ulong Raw; [FieldOffset(0)] public Guid Key; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Filter
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public nint Provider;
        public Blob ProviderData;
        public Guid Layer;
        public Guid SubLayer;
        public Value Weight;
        public uint ConditionCount;
        public nint Conditions;
        public ActionData Action;
        public ContextUnion Context;
        public nint Reserved;
        public ulong Id;
        public Value EffectiveWeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubLayer
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public nint Provider;
        public Blob ProviderData;
        public ushort Weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Session
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public uint TransactionTimeout;
        public uint ProcessId;
        public nint Sid;
        public nint Username;
        public int KernelMode;
    }

    private sealed class EngineHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => Native.FwpmEngineClose0(handle) == 0;
    }

    private static class Native
    {
        [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint FwpmEngineOpen0(string? server, uint authentication, nint identity, ref Session session, out EngineHandle engine);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmEngineClose0(nint engine);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmSubLayerAdd0(EngineHandle engine, ref SubLayer layer, nint descriptor);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmTransactionBegin0(EngineHandle engine, uint flags);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmTransactionCommit0(EngineHandle engine);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmTransactionAbort0(EngineHandle engine);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmFilterAdd0(EngineHandle engine, ref Filter filter, nint descriptor, out ulong id);
        [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint FwpmGetAppIdFromFileName0(string fileName, out nint appId);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern void FwpmFreeMemory0(ref nint memory);
    }
}
