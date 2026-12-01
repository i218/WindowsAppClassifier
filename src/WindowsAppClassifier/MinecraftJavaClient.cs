using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace WindowsAppClassifier;

internal static class MinecraftJavaClient
{
    private static readonly Lazy<LaunchCatalog> Catalog = new(ReadCatalog);
    internal static string DisplayName => Catalog.Value.DisplayName;
    private const int ProcessCommandLineInformation = 60;
    private const int CommandLineBufferBytes = 65_568;

    internal static bool IsJavaExecutable(string executable) =>
        string.Equals(executable, "java.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(executable, "javaw.exe", StringComparison.OrdinalIgnoreCase);

    internal static unsafe bool IsClient(SafeProcessHandle process)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CommandLineBufferBytes);
        try
        {
            fixed (byte* start = buffer)
            {
                if (NtQueryInformationProcess(process, ProcessCommandLineInformation, start, CommandLineBufferBytes,
                        out var bytesWritten) != 0
                    || bytesWritten < sizeof(UnicodeString) || bytesWritten > CommandLineBufferBytes)
                {
                    return false;
                }

                var line = *(UnicodeString*)start;
                var offset = (nuint)line.Buffer - (nuint)start;
                if (offset < (nuint)sizeof(UnicodeString) || offset > (nuint)bytesWritten
                    || (offset & 1) != 0 || (line.Length & 1) != 0 || line.Length == 0
                    || (nuint)line.Length > (nuint)bytesWritten - offset
                    || offset + line.Length + sizeof(char) > CommandLineBufferBytes)
                {
                    return false;
                }

                var command = new Span<char>(start + (int)offset, line.Length / sizeof(char) + 1);
                command[^1] = '\0';
                return MatchesCommandLine(command);
            }
        }
        catch (EntryPointNotFoundException)
        {
            // This Windows information class is optional evidence.
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static unsafe bool MatchesCommandLine(Span<char> terminatedCommandLine)
    {
        if (terminatedCommandLine.Length < 2 || terminatedCommandLine[^1] != '\0'
            || terminatedCommandLine[..^1].IndexOf('\0') >= 0)
        {
            return false;
        }

        fixed (char* command = terminatedCommandLine)
        {
            var args = CommandLineToArgv(command, out var count);
            if (args is null)
            {
                return false;
            }

            try
            {
                return MatchesArguments(args, count);
            }
            finally
            {
                // Native argv includes every argument, including any game sign-in data. Never copy it to strings.
                for (var i = 0; i < count; i++)
                {
                    new Span<char>(args[i], Argument(args[i]).Length).Clear();
                }
                _ = LocalFree((nint)args);
            }
        }
    }

    private static unsafe bool MatchesArguments(char** args, int count)
    {
        // argv[0] is the executable. Skip JVM options and their operands to find the launch entry point.
        for (var i = 1; i < count; i++)
        {
            var argument = Argument(args[i]);
            if (argument.IsEmpty || argument[0] == '@' || argument is "-jar" or "-m" or "--module" or "--source"
                || argument.StartsWith("--module=", StringComparison.Ordinal)
                || argument.StartsWith("--source=", StringComparison.Ordinal))
            {
                return false;
            }

            if (argument is "-cp" or "-classpath" or "--class-path" or "-p" or "--module-path"
                or "--upgrade-module-path" or "--add-modules" or "--limit-modules" or "--add-opens"
                or "--add-exports" or "--add-reads" or "--patch-module" or "--enable-native-access")
            {
                i++;
                continue;
            }
            if (argument[0] == '-')
            {
                continue;
            }

            foreach (var signature in Catalog.Value.Signatures)
            {
                if (Contains(signature.MainClasses, argument))
                {
                    return signature.ClientOption is null || MatchesMode(args, i + 1, count, signature);
                }
            }
            return false;
        }
        return false;
    }

    private static unsafe bool MatchesMode(char** args, int start, int count, LaunchSignature signature)
    {
        var flag = signature.ClientOption!;
        var matched = false;
        for (var i = start; i < count; i++)
        {
            var argument = Argument(args[i]);
            ReadOnlySpan<char> value;
            if (argument.SequenceEqual(flag))
            {
                if (++i == count)
                {
                    return false;
                }
                value = Argument(args[i]);
            }
            else if (argument.Length > flag.Length && argument[flag.Length] == '='
                     && argument[..flag.Length].SequenceEqual(flag))
            {
                value = argument[(flag.Length + 1)..];
            }
            else
            {
                continue;
            }

            var clientValue = Contains(signature.ClientValues, value);
            if (Contains(signature.RejectedValues, value) || (!signature.AllowMultiple && (matched || !clientValue)))
            {
                return false;
            }
            matched |= clientValue;
        }
        return matched;
    }

    private static bool Contains(string[] values, ReadOnlySpan<char> candidate)
    {
        foreach (var value in values)
        {
            if (candidate.SequenceEqual(value))
            {
                return true;
            }
        }
        return false;
    }

    private static LaunchCatalog ReadCatalog()
    {
        using var stream = typeof(MinecraftJavaClient).Assembly
            .GetManifestResourceStream("WindowsAppClassifier.Catalog.minecraft-java.json")
            ?? throw new InvalidOperationException("Missing Minecraft Java launch catalog.");
        var catalog = JsonSerializer.Deserialize<LaunchCatalog>(stream, CatalogJsonOptions)
            ?? throw new InvalidOperationException("Missing Minecraft Java launch signatures.");
        var classes = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(catalog.DisplayName) || catalog.Signatures.Length == 0
            || catalog.Signatures.Any(signature => signature.Sources.Length == 0 || signature.MainClasses.Length == 0
                || signature.MainClasses.Any(name => !classes.Add(name))
                || ((signature.ClientOption is null) != (signature.ClientValues.Length == 0))))
        {
            throw new InvalidOperationException("Invalid Minecraft Java launch catalog.");
        }
        return catalog;
    }

    private static readonly JsonSerializerOptions CatalogJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record LaunchCatalog(string DisplayName, LaunchSignature[] Signatures);

    private sealed record LaunchSignature(string[] Sources, string[] MainClasses)
    {
        public string? ClientOption { get; init; }
        public string[] ClientValues { get; init; } = [];
        public string[] RejectedValues { get; init; } = [];
        public bool AllowMultiple { get; init; }
    }

    private static unsafe ReadOnlySpan<char> Argument(char* argument) =>
        MemoryMarshal.CreateReadOnlySpanFromNullTerminated(argument);

    [StructLayout(LayoutKind.Sequential)]
    private readonly unsafe struct UnicodeString
    {
        internal readonly ushort Length;
        private readonly ushort _maximumLength;
        internal readonly char* Buffer;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern unsafe int NtQueryInformationProcess(
        SafeProcessHandle process, int informationClass, byte* buffer, int length, out int returnedLength);

    [DllImport("shell32.dll", EntryPoint = "CommandLineToArgvW", ExactSpelling = true)]
    private static extern unsafe char** CommandLineToArgv(char* commandLine, out int count);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);
}
