using System.Runtime.InteropServices;

namespace WindowsAppClassifier;

internal interface INvidiaProfileSession : IDisposable
{
    NvidiaProfileInfo? Find(string executable);
}

internal sealed class LocalNvidiaProvider(Func<INvidiaProfileSession?> openSession, TimeProvider time)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);
    private Dictionary<string, NvidiaProfileInfo?>? _active;
    private long _refreshedAt;
    private bool _driverUnavailable;

    internal LocalNvidiaProvider() : this(NvidiaProfileSession.TryOpen, TimeProvider.System) { }

    internal IReadOnlyDictionary<string, NvidiaProfileInfo?> ReadCurrent(
        IReadOnlyList<ProcessImage> images, CancellationToken token)
    {
        var now = time.GetTimestamp();
        if (_active is null || time.GetElapsedTime(_refreshedAt, now) >= RefreshInterval)
        {
            _active = null;
            _driverUnavailable = false;
            _refreshedAt = now;
        }

        var current = new Dictionary<string, NvidiaProfileInfo?>(StringComparer.OrdinalIgnoreCase);
        INvidiaProfileSession? session = null;
        try
        {
            foreach (var image in images)
            {
                token.ThrowIfCancellationRequested();
                if (image.Path is not { } path || !current.TryAdd(path, null))
                {
                    continue;
                }

                if (_active?.TryGetValue(path, out var cached) == true)
                {
                    current[path] = cached;
                }
                else if (!_driverUnavailable && LocalFiles.TryLocal(() => LocalFiles.Validate(path, false)) is { } local)
                {
                    session ??= openSession();
                    _driverUnavailable = session is null;
                    current[path] = session?.Find(local);
                }
            }
        }
        finally
        {
            session?.Dispose();
        }
        _active = current;
        return current;
    }

    internal void Clear() => _active = null;
}

internal sealed unsafe class NvidiaProfileSession : INvidiaProfileSession
{
    private const int NameCapacity = 2048;
    private static readonly Lazy<DriverApi?> Driver = new(BindDriver);

    private readonly DriverApi _api;
    private nint _session;

    private NvidiaProfileSession(DriverApi api, nint session)
    {
        _api = api;
        _session = session;
    }

    internal static NvidiaProfileSession? TryOpen()
    {
        var api = Driver.Value;
        if (api is null || api.Initialize() != 0)
        {
            return null;
        }

        if (api.CreateSession(out var session) == 0 && session != 0)
        {
            if (api.LoadSettings(session) == 0)
            {
                return new NvidiaProfileSession(api, session);
            }
            _ = api.DestroySession(session);
        }
        _ = api.Unload();
        return null;
    }

    public NvidiaProfileInfo? Find(string executable)
    {
        if (executable.Length >= NameCapacity)
        {
            return null;
        }

        var application = new ApplicationData { Version = (uint)sizeof(ApplicationData) | (4u << 16) };
        fixed (char* name = executable)
        {
            const uint commandLineMatch = 1u << 1;
            if (_api.FindApplication(_session, name, out var profileHandle, &application) != 0
                || application.IsPredefined != 1 || (application.Flags & commandLineMatch) != 0)
            {
                return null;
            }

            var profile = new ProfileData { Version = (uint)sizeof(ProfileData) | (1u << 16) };
            if (_api.GetProfile(_session, profileHandle, &profile) != 0 || profile.IsPredefined != 1)
            {
                return null;
            }

            var title = new string(profile.Name, 0, NameCapacity).Split('\0', 2)[0].Trim();
            return title.Length is > 0 and <= 256 && title.IndexOfAny(['\\', '/']) < 0 && !title.Any(char.IsControl)
                ? new NvidiaProfileInfo(title)
                : null;
        }
    }

    public void Dispose()
    {
        var session = Interlocked.Exchange(ref _session, 0);
        if (session != 0)
        {
            _ = _api.DestroySession(session);
            _ = _api.Unload();
        }
    }

    private static DriverApi? BindDriver()
    {
        try
        {
            // These identifiers and layouts are from NVIDIA's public NVAPI interface and DRS headers.
            var initialize = Bind<Operation>(0x0150e828);
            var unload = Bind<Operation>(0xd22bdd7e);
            var create = Bind<Create>(0x0694d52e);
            var load = Bind<SessionOperation>(0x375dbd6b);
            var destroy = Bind<SessionOperation>(0xdad9cff8);
            var find = Bind<FindApplication>(0xeee566b2);
            var profile = Bind<GetProfile>(0x61cd6fd6);
            return initialize is not null && unload is not null && create is not null && load is not null
                && destroy is not null && find is not null && profile is not null
                ? new DriverApi(initialize, unload, create, load, destroy, find, profile)
                : null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    private static T? Bind<T>(uint id) where T : Delegate
    {
        var address = Environment.Is64BitProcess ? Query64(id) : Query32(id);
        return address == 0 ? null : Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint Query64(uint id);

    [DllImport("nvapi.dll", EntryPoint = "nvapi_QueryInterface", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint Query32(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Operation();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Create(out nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SessionOperation(nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FindApplication(nint session, char* name, out nint profile, ApplicationData* data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetProfile(nint session, nint profile, ProfileData* data);

    private sealed record DriverApi(Operation Initialize, Operation Unload, Create CreateSession,
        SessionOperation LoadSettings, SessionOperation DestroySession, FindApplication FindApplication, GetProfile GetProfile);

    [StructLayout(LayoutKind.Sequential)]
    private struct ApplicationData
    {
        public uint Version;
        public uint IsPredefined;
        public fixed char AppName[NameCapacity];
        public fixed char FriendlyName[NameCapacity];
        public fixed char Launcher[NameCapacity];
        public fixed char FileInFolder[NameCapacity];
        public uint Flags;
        public fixed char CommandLine[NameCapacity];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProfileData
    {
        public uint Version;
        public fixed char Name[NameCapacity];
        public uint GpuSupport;
        public uint IsPredefined;
        public uint ApplicationCount;
        public uint SettingCount;
    }
}
