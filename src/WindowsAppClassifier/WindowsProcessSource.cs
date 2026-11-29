using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WindowsAppClassifier;

internal readonly record struct ImageMetadata(string? ProductName, string? CompanyName, string? OriginalFilename);
internal sealed record ProcessImage(string Executable, string? Path, ImageMetadata Metadata);

internal sealed class WindowsProcessSource
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private readonly int _sessionId = GetSessionId();

    internal IReadOnlyList<ProcessImage> Scan(CancellationToken cancellationToken)
    {
        var images = new List<ProcessImage>();
        var byPath = new Dictionary<string, ProcessImage>(StringComparer.OrdinalIgnoreCase);
        var processes = Process.GetProcesses();
        var pathBuffer = ArrayPool<char>.Shared.Rent(32_768);
        try
        {
            foreach (var process in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (process.Id == 0 || process.SessionId != _sessionId)
                    {
                        continue;
                    }

                    var path = ReadImagePath(process.Id, pathBuffer);
                    if (path is null)
                    {
                        var name = process.ProcessName;
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            images.Add(new ProcessImage(
                                name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe",
                                null, default));
                        }
                        continue;
                    }

                    if (!byPath.TryGetValue(path, out var image))
                    {
                        image = new ProcessImage(Path.GetFileName(path), path, ReadMetadata(path));
                        byPath.Add(path, image);
                    }
                    images.Add(image);
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
                {
                    // A process can disappear or become inaccessible during enumeration.
                }
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
            ArrayPool<char>.Shared.Return(pathBuffer, clearArray: true);
        }

        return images;
    }

    private static int GetSessionId()
    {
        using var current = Process.GetCurrentProcess();
        return current.SessionId;
    }

    private static unsafe string? ReadImagePath(int processId, char[] buffer)
    {
        using var handle = OpenProcess(ProcessQueryLimitedInformation, 0, processId);
        if (handle.IsInvalid)
        {
            return null;
        }

        var size = buffer.Length;
        fixed (char* path = buffer)
        {
            return QueryFullProcessImageName(handle, 0, path, ref size) != 0
                ? new string(path, 0, size)
                : null;
        }
    }

    private static ImageMetadata ReadMetadata(string path)
    {
        try
        {
            LocalFiles.Validate(path, directory: false);
            var metadata = FileVersionInfo.GetVersionInfo(path);
            return new ImageMetadata(metadata.ProductName, metadata.CompanyName, metadata.OriginalFilename);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException
                                  or Win32Exception or NotSupportedException)
        {
            return default;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, int inheritHandle, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true)]
    private static extern unsafe int QueryFullProcessImageName(SafeProcessHandle process, int flags, char* path, ref int size);
}
