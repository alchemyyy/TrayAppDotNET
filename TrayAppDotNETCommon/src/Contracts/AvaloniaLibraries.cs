using System.Security.Cryptography;

namespace TrayAppDotNETCommon.Contracts;

/// <summary>One immutable native rendering stack and the app that references it. Linked into the net48 installer.</summary>
internal sealed class AvaloniaLibraries
{
    private const string SharedRoot = "SharedLibs";
    internal const string ReferenceExtension = ".ref";
    internal const string PackageExtension = ".avalonia.version";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal static readonly string RelativeRoot = Path.Combine(SharedRoot, "Avalonia");

    private readonly string _applicationName;

    private AvaloniaLibraries(string applicationName, string version, string sourceDirectory, string sourceReference)
    {
        _applicationName = applicationName;
        Version = version;
        SourceDirectory = sourceDirectory;
        SourceReference = sourceReference;
        RelativeDirectory = Path.Combine(RelativeRoot, version);
        RelativeReference = Path.Combine(RelativeDirectory, applicationName + ReferenceExtension);

        foreach (string name in TrayAppDotNETInstallContract.SharedNativeDllNames)
        {
            string path = Path.Combine(sourceDirectory, name);
            if (!File.Exists(path)) throw new FileNotFoundException($"Missing Avalonia {version} library: {path}", path);
        }
    }

    internal string Version { get; }
    internal string SourceDirectory { get; }
    internal string SourceReference { get; }
    internal string RelativeDirectory { get; }
    internal string RelativeReference { get; }

    internal static bool IsLibrary(string fileName) =>
        TrayAppDotNETInstallContract.SharedNativeDllNames.Contains(fileName, Names)
        || TrayAppDotNETInstallContract.OptionalSharedNativeDllNames.Contains(fileName, Names);

    /// <summary>Read the incoming app's pin, never the older update worker's build constants.</summary>
    internal static AvaloniaLibraries? Find(string sourceRoot, string applicationName)
    {
        // Single-app release zips must also work with deployed workers that only copy root DLLs
        string packageReference = Path.Combine(sourceRoot, applicationName + PackageExtension);
        if (File.Exists(packageReference))
            return new AvaloniaLibraries(applicationName, ReadVersion(packageReference), sourceRoot, packageReference);

        string root = Path.Combine(sourceRoot, RelativeRoot);
        if (!Directory.Exists(root)) return null;

        AvaloniaLibraries? result = null;
        foreach (string directory in Directory.EnumerateDirectories(root))
        {
            string reference = Path.Combine(directory, applicationName + ReferenceExtension);
            if (!File.Exists(reference)) continue;
            string version = ReadVersion(reference);
            if (!Names.Equals(version, Path.GetFileName(directory)) || result != null)
                throw new InvalidDataException($"Conflicting Avalonia references for {applicationName}: {reference}");

            result = new AvaloniaLibraries(applicationName, version, directory, reference);
        }

        if (result == null && !TrayAppDotNETInstallContract.SharedNativeDllNames.All(name => File.Exists(Path.Combine(sourceRoot, name))))
            throw new InvalidDataException($"Missing Avalonia reference for {applicationName} in {root}");

        return result;
    }

    /// <summary>An app installed by a pre-versioning worker has only its exe and the loose native libraries.</summary>
    internal static AvaloniaLibraries FromLooseFiles(string sourceRoot, string applicationName) =>
        new(applicationName, TrayAppDotNETAppCatalog.AvaloniaVersion, sourceRoot, Path.Combine(sourceRoot, applicationName + PackageExtension));

    private static string ReadVersion(string reference)
    {
        string version = File.ReadAllText(reference).Trim();
        if (!IsVersion(version)) throw new InvalidDataException($"Invalid Avalonia version in {reference}");
        return version;
    }

    private static bool IsVersion(string name) =>
        name.Length > 0 && name[0] is >= '0' and <= '9' && name[name.Length - 1] != '.'
        && name.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '.' or '-' or '+');

    /// <summary>Publish dependencies before the executable, keeping the previous pin until the copy succeeds.</summary>
    internal void Install(string destinationRoot, Action? installExecutable, Action<string> log)
    {
        InstallFiles(destinationRoot);
        string reference = Path.Combine(destinationRoot, RelativeReference);
        bool addReference = !File.Exists(reference);
        try
        {
            if (addReference) File.WriteAllText(reference, Version + Environment.NewLine);
            installExecutable?.Invoke();
        }
        catch
        {
            if (addReference) TryDelete(reference, log);
            throw;
        }

        Prune(destinationRoot, _applicationName, Version, log);
    }

    /// <summary>Run under the directory lock. The update journal owns the app's pin, never another app's DLLs.</summary>
    internal void InstallFiles(string destinationRoot)
    {
        string destination = Path.Combine(destinationRoot, RelativeDirectory);
        if (Names.Equals(SourceDirectory, destination)) return;
        EnsureDirectory(Path.Combine(destinationRoot, SharedRoot));
        EnsureDirectory(Path.Combine(destinationRoot, RelativeRoot));
        EnsureDirectory(destination);
        foreach (string name in TrayAppDotNETInstallContract.SharedNativeDllNames) InstallFile(name);
        foreach (string name in TrayAppDotNETInstallContract.OptionalSharedNativeDllNames)
        {
            if (File.Exists(Path.Combine(SourceDirectory, name))) InstallFile(name);
        }

        void InstallFile(string name)
        {
            string source = Path.Combine(SourceDirectory, name);
            string target = Path.Combine(destination, name);
            if (File.Exists(target))
            {
                if (!FilesEqual(source, target))
                    throw new InvalidDataException($"Avalonia {Version} already contains a different {name}.");
                return;
            }

            // An interrupted copy must not leave a partial DLL under its final name
            string temporary = target + ".tmp";
            File.Delete(temporary);
            File.Copy(source, temporary, overwrite: false);
            File.Move(temporary, target);
        }
    }

    private static void EnsureDirectory(string directory)
    {
        if ((Directory.CreateDirectory(directory).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Shared library directory is a link: {directory}");
    }

    internal static bool FilesEqual(string firstPath, string secondPath)
    {
        using FileStream first = File.OpenRead(firstPath);
        using FileStream second = File.OpenRead(secondPath);
        if (first.Length != second.Length) return false;
        using SHA256 hash = SHA256.Create();
        return hash.ComputeHash(first).SequenceEqual(hash.ComputeHash(second));
    }

    /// <summary>Reclaim only known DLLs in this install root, after the exe change commits under the directory lock.</summary>
    internal static void Prune(string destinationRoot, string applicationName, string? installedVersion, Action<string> log)
    {
        try
        {
            // A journal can temporarily hide an exe or its pin while the old build is still recoverable
            bool pendingRecovery = Directory.EnumerateFiles(destinationRoot, ".tadn-update-*.journal").Any();

            string shared = Path.Combine(destinationRoot, SharedRoot);
            string root = Path.Combine(destinationRoot, RelativeRoot);
            HashSet<string> installed = new(Names);
            foreach (string executable in Directory.EnumerateFiles(destinationRoot, "*.exe"))
            {
                if (TrayAppDotNETInstallContract.IsAppExecutableName(executable))
                    installed.Add(Path.GetFileNameWithoutExtension(executable));
            }

            if (!Directory.Exists(root))
            {
                if (!pendingRecovery && installed.Count == 0) DeleteLibraries(destinationRoot, log);
                return;
            }
            if (!IsOrdinaryDirectory(shared) || !IsOrdinaryDirectory(root)) return;

            // An in-place update of an extracted single-app zip also retires its transport pin
            TryDelete(Path.Combine(destinationRoot, applicationName + PackageExtension), log);

            HashSet<string> versioned = new(Names);
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                string version = Path.GetFileName(directory);
                if (!IsVersion(version) || !IsOrdinaryDirectory(directory)) continue;

                bool inUse = false;
                foreach (string reference in Directory.EnumerateFiles(directory, "*TrayAppDotNET" + ReferenceExtension))
                {
                    string owner = Path.GetFileNameWithoutExtension(reference);
                    bool superseded = Names.Equals(owner, applicationName) && !Names.Equals(version, installedVersion);
                    if (superseded || (!pendingRecovery && !installed.Contains(owner)))
                    {
                        TryDelete(reference, log);
                        continue;
                    }

                    inUse = true;
                    if (Names.Equals(File.ReadAllText(reference).Trim(), version)) versioned.Add(owner);
                }

                if (pendingRecovery || inUse) continue;
                DeleteLibraries(directory, log);
                RemoveIfEmpty(directory);
            }

            if (pendingRecovery) return;

            // A sibling without a reference is still using the pre-versioning layout
            if (installed.IsSubsetOf(versioned)) DeleteLibraries(destinationRoot, log);
            RemoveIfEmpty(root);
            RemoveIfEmpty(shared);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log($"Avalonia library cleanup postponed: {exception.Message}");
        }
    }

    private static bool IsOrdinaryDirectory(string path) =>
        Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static void RemoveIfEmpty(string directory)
    {
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

    private static void DeleteLibraries(string directory, Action<string> log)
    {
        foreach (string name in TrayAppDotNETInstallContract.SharedNativeDllNames) TryDelete(Path.Combine(directory, name), log);
        foreach (string name in TrayAppDotNETInstallContract.OptionalSharedNativeDllNames) TryDelete(Path.Combine(directory, name), log);
    }

    private static void TryDelete(string path, Action<string> log)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log($"Could not remove unused {path}: {exception.Message}");
        }
    }
}
