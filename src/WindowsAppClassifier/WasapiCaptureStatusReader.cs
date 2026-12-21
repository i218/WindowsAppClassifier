using System.Runtime.InteropServices;

namespace WindowsAppClassifier;

/// <summary>Observes WASAPI session metadata on capture endpoints for a known Windows process.</summary>
public sealed class WasapiCaptureStatusReader
{
    private readonly Func<uint, CancellationToken, ActivityState> _read;

    /// <summary>Creates a reader that uses Windows Core Audio metadata.</summary>
    public WasapiCaptureStatusReader() : this(WasapiCaptureSessions.Read) { }

    internal WasapiCaptureStatusReader(Func<uint, CancellationToken, ActivityState> read) => _read = read;

    /// <summary>
    /// Reads capture-session activity for a process. Missing or ambiguous sessions yield Unknown.
    /// The result describes audio session state, independently of call activity or application mute.
    /// </summary>
    public Task<ActivityState> ReadAsync(int processId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processId);
        return Task.Run(() =>
        {
            try
            {
                var state = _read((uint)processId, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return state;
            }
            catch (COMException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ActivityState.Unknown;
            }
        }, cancellationToken);
    }
}

internal static class WasapiCaptureSessions
{
    private static readonly Guid DeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private const int CaptureDataFlow = 1;
    private const uint ActiveDevice = 1;
    private const uint ClassContextAll = 23;

    internal static ActivityState Read(uint processId, CancellationToken token)
    {
        var type = Type.GetTypeFromCLSID(DeviceEnumeratorClass, throwOnError: true)!;
        var devices = (IDeviceEnumerator)Activator.CreateInstance(type)!;
        try
        {
            devices.EnumAudioEndpoints(CaptureDataFlow, ActiveDevice, out var endpoints);
            try
            {
                var observations = new List<CaptureSession>();
                endpoints.GetCount(out var endpointCount);
                for (uint i = 0; i < endpointCount; i++)
                {
                    token.ThrowIfCancellationRequested();
                    endpoints.Item(i, out var endpoint);
                    try { ReadEndpoint(endpoint, observations, token); }
                    finally { Marshal.ReleaseComObject(endpoint); }
                }
                return Evaluate(processId, observations);
            }
            finally { Marshal.ReleaseComObject(endpoints); }
        }
        finally { Marshal.ReleaseComObject(devices); }
    }

    private static void ReadEndpoint(IDevice endpoint, List<CaptureSession> observations, CancellationToken token)
    {
        var managerId = typeof(ISessionManager).GUID;
        endpoint.Activate(ref managerId, ClassContextAll, IntPtr.Zero, out var managerObject);
        try
        {
            ((ISessionManager)managerObject).GetSessionEnumerator(out var sessions);
            try
            {
                sessions.GetCount(out var count);
                for (var i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    sessions.GetSession(i, out var sessionObject);
                    try
                    {
                        var session = (ISessionControl)sessionObject;
                        var ownerStatus = session.GetProcessId(out var owner);
                        session.GetState(out var state);
                        observations.Add(new CaptureSession(ownerStatus == 0 && owner != 0 ? owner : null, state));
                    }
                    finally { Marshal.ReleaseComObject(sessionObject); }
                }
            }
            finally { Marshal.ReleaseComObject(sessions); }
        }
        finally { Marshal.ReleaseComObject(managerObject); }
    }

    internal static ActivityState Evaluate(uint processId, IEnumerable<CaptureSession> sessions)
    {
        var foundInactive = false;
        var ambiguous = false;
        foreach (var session in sessions)
        {
            if (session.ProcessId == processId && session.State == 1) { return ActivityState.Active; }
            foundInactive |= session.ProcessId == processId && session.State == 0;
            ambiguous |= session.ProcessId is null && session.State != 2;
        }
        return foundInactive && !ambiguous ? ActivityState.Inactive : ActivityState.Unknown;
    }

    internal readonly record struct CaptureSession(uint? ProcessId, int State);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint stateMask, out IDeviceCollection endpoints);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid interfaceId, uint classContext, IntPtr activation,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionManager
    {
        // Slots inherited from IAudioSessionManager.
        void _VtblGap1_2();
        void GetSessionEnumerator(out ISessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionControl
    {
        void GetState(out int state);
        // Remaining IAudioSessionControl slots followed by two IAudioSessionControl2 identifiers.
        void _VtblGap1_10();
        [PreserveSig] int GetProcessId(out uint processId);
    }
}
