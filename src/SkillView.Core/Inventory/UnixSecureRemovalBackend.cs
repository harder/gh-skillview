using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SkillView.Inventory;

internal sealed partial class UnixSecureRemovalBackend : ISecureRemovalBackend
{
    private const int MaxInterruptedAttempts = 8;
    private const int StatBufferSize = 512;
    private const int InitialLinuxFinalPathCapacity = 512;
    private const int MaxLinuxFinalPathCapacity = 32_768;
    private const string LinuxDeletedPathSuffix = " (deleted)";
    private const int MacAttributeBufferCapacity = 8_192;
    private const int MacNonBlocking = 0x00000004;
    private const uint FileTypeMask = 0xF000;
    private const uint DirectoryType = 0x4000;
    private const uint SymlinkType = 0xA000;
    private readonly Action? _directoryIdentityCapturedForTests;
    private readonly Action? _linkTargetObservedForTests;
    private readonly Action? _rootIdentityCapturedForTests;

    internal UnixSecureRemovalBackend(
        Action? directoryIdentityCapturedForTests = null,
        Action? linkTargetObservedForTests = null,
        Action? rootIdentityCapturedForTests = null)
    {
        _directoryIdentityCapturedForTests = directoryIdentityCapturedForTests;
        _linkTargetObservedForTests = linkTargetObservedForTests;
        _rootIdentityCapturedForTests = rootIdentityCapturedForTests;
    }

    private static readonly PlatformSupport CurrentPlatformSupport =
        DetectCurrentPlatformSupport();

    internal static bool IsSupportedOnCurrentPlatform =>
        CurrentPlatformSupport.IsSupported;

    internal static string? UnsupportedReason => CurrentPlatformSupport.Error;

    internal static bool IsRegularFileInspectionSupported => OperatingSystem.IsLinux()
        ? TryGetLinuxStatLayout(RuntimeInformation.ProcessArchitecture, BitConverter.IsLittleEndian, out _)
        : OperatingSystem.IsMacOS() && IsMacPlatformSupported(RuntimeInformation.ProcessArchitecture, BitConverter.IsLittleEndian);

    // Non-destructive payload reads reject special files and final symlinks
    // before creating a stream. O_NONBLOCK prevents FIFO admission from hanging.
    internal static FileStream OpenRegularFileForSnapshot(string path, out int? unixMode)
    {
        if (!IsRegularFileInspectionSupported) throw new IOException("Native regular-file inspection has no verified ABI on this platform.");
        using var buffer = new StatBuffer();
        var flags = OperatingSystem.IsMacOS()
            ? 0x00000100 | 0x01000000 | MacNonBlocking
            : LinuxOpenFlags.NoFollow | LinuxOpenFlags.CloseOnExec | LinuxOpenFlags.NonBlocking;
        var descriptor = OpenWithRetry(path, flags);
        if (descriptor < 0) throw new IOException(LastError("open payload file failed"));
        using var native = new SafeUnixHandle(descriptor);
        var identity = ReadStat(native, buffer.Pointer);
        if (identity.FileType != 0x8000) throw new IOException("payload entry is not a regular file");
        MakeVerifiedRegularFileBlocking(native, CancellationToken.None);
        unixMode = (int)(identity.Mode & 0xFFF);
        var handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
        native.SetHandleAsInvalid();
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    internal static OwnedDirectoryLease OpenOwnedDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var canonicalParent = RealPath(Path.GetDirectoryName(full) ?? throw new IOException("payload directory has no parent"));
        var handle = OpenAbsoluteDirectory(Path.Combine(canonicalParent, Path.GetFileName(full)), out var parent, out _);
        parent.Dispose();
        return CreateOwnedDirectoryLease(handle);
    }

    private static OwnedDirectoryLease CreateOwnedDirectoryLease(SafeUnixHandle handle)
    {
        try
        {
            var canonical = ReadFinalPath(handle);
            var backend = new UnixSecureRemovalBackend();
            return new OwnedDirectoryLease(token =>
            {
                token.ThrowIfCancellationRequested();
                if (!PathIdentity.Equals(ReadFinalPath(handle), canonical))
                    throw new IOException("owned staging directory was moved; retained for review");
                using var buffer = new StatBuffer();
                return backend.CaptureDirectoryValidation(handle, canonical, buffer);
            }, handle.Dispose);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static NativePayloadRoot WalkPayload(string path, int maxDepth,
        Func<NativePayloadItem, PayloadFileEvidence?> observe, CancellationToken token, Action<NativePayloadItem>? observeRoot = null)
    {
        token.ThrowIfCancellationRequested();
        var full = Path.GetFullPath(path);
        var canonicalParent = RealPath(Path.GetDirectoryName(full) ?? throw new IOException("payload directory has no parent"));
        using var root = OpenAbsoluteDirectory(Path.Combine(canonicalParent, Path.GetFileName(full)), out var parent, out var rootName);
        using var rootParent = parent;
        return WalkOpenedPayload(root, parent, rootName, maxDepth, observe, token, observeRoot: observeRoot);
    }

    private static NativePayloadRoot WalkOpenedPayload(SafeUnixHandle root, SafeUnixHandle parent, string rootName,
        int maxDepth, Func<NativePayloadItem, PayloadFileEvidence?> observe, CancellationToken token, bool flushToDisk = false, Action<NativePayloadItem>? observeRoot = null)
    {
        token.ThrowIfCancellationRequested();
        using var buffer = new StatBuffer();
        var rootBefore = ReadStat(root, buffer.Pointer);
        var canonical = ReadFinalPath(root);
        observeRoot?.Invoke(new("", "directory", null, (int)(rootBefore.Mode & 0xFFF), null, null, ToSecureIdentity(rootBefore, canonical), root));
        var observations = new List<(string Path, NativeStat Identity, string? LinkHash, PayloadFileEvidence? FileEvidence)>();
        var frames = new Stack<(DirectoryFrame Frame, NativeStat Before, string Relative)>();
        frames.Push((new DirectoryFrame(root, parent, rootName, canonical, 0, ownsParent: false, ownsDirectory: false), rootBefore, ""));
        try
        {
            while (frames.TryPeek(out var current))
            {
                token.ThrowIfCancellationRequested();
                if (!current.Frame.TryReadNext(out var entry, out var error))
                {
                    if (error is not null) throw new IOException(error);
                    if (!Matches(current.Before, ReadStat(current.Frame.Directory, buffer.Pointer)))
                        throw new IOException("payload directory changed during comparison");
                    if (flushToDisk) FlushStateDirectory(current.Frame.Directory, token);
                    frames.Pop().Frame.Dispose();
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (entry is null) continue;
                if (!TryReadStatAt(current.Frame.Directory, entry.Value.Name, buffer.Pointer,
                        out var before, out var statError))
                    throw new IOException(statError ?? "payload entry disappeared during comparison");
                if (entry.Value.Inode != 0 && entry.Value.Inode != before.Inode)
                    throw new IOException("payload entry changed before it could be opened");
                if (before.Device != rootBefore.Device) throw new IOException("cross-filesystem payload traversal refused");
                var relative = current.Relative + entry.Value.Name;
                if (observations.Count >= 10_000) throw new IOException("payload entry limit exceeded");
                observations.Add((relative, before, null, null));
                if (before.IsSymlink)
                {
                    var bytes = new byte[32 * 1024];
                    token.ThrowIfCancellationRequested();
                    var length = ReadLinkAtWithRetry(current.Frame.Directory.FileDescriptor, entry.Value.Name, bytes);
                    if (length < 0 || length >= bytes.Length) throw new IOException("payload link inspection failed or exceeded limit");
                    observations[^1] = (relative, before, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(0, (int)length))), null);
                    observe(new(relative, "link", null, (int)(before.Mode & 0xFFF), bytes.AsSpan(0, (int)length).ToArray(),
                        Encoding.UTF8.GetString(bytes, 0, (int)length), ToSecureIdentity(before, ""),
                        NativeParentHandle: current.Frame.Directory, NativeName: entry.Value.Name));
                    token.ThrowIfCancellationRequested();
                    if (!TryReadStatAt(current.Frame.Directory, entry.Value.Name, buffer.Pointer, out var after, out _)
                        || !Matches(before, after)) throw new IOException("payload link changed during comparison");
                }
                else if (before.IsDirectory)
                {
                    if (current.Frame.Depth >= maxDepth) throw new IOException("payload depth limit exceeded");
                    SafeUnixHandle? child = OpenDirectoryAt(current.Frame.Directory, entry.Value.Name, refuseNestedMount: true);
                    try
                    {
                        var opened = ReadStat(child, buffer.Pointer);
                        if (!Matches(before, opened)) throw new IOException("payload directory changed before open");
                        observe(new(relative, "directory", null, (int)(opened.Mode & 0xFFF), null, null, ToSecureIdentity(opened, ""), child, current.Frame.Directory, entry.Value.Name));
                        frames.Push((new DirectoryFrame(child, current.Frame.Directory, entry.Value.Name, relative,
                            current.Frame.Depth + 1, ownsParent: false), opened, relative + "/"));
                        child = null;
                    }
                    finally { child?.Dispose(); }
                }
                else
                {
                    if (before.FileType != 0x8000) throw new IOException("payload entry is not a regular file");
                    using var child = OpenPayloadFile(current.Frame.Directory, entry.Value.Name);
                    var opened = ReadStat(child, buffer.Pointer);
                    if (!Matches(before, opened)) throw new IOException("payload file changed before open");
                    MakeVerifiedRegularFileBlocking(child, token);
                    var duplicate = DupWithRetry(child.FileDescriptor);
                    if (duplicate < 0) throw new IOException("duplicate payload handle failed");
                    using var stream = new FileStream(new SafeFileHandle(new IntPtr(duplicate), ownsHandle: true), FileAccess.Read);
                    var evidence = observe(new(relative, "file", stream, (int)(opened.Mode & 0xFFF), null, null, ToSecureIdentity(opened, ""), child, current.Frame.Directory, entry.Value.Name))
                        ?? throw new IOException("payload file evidence is missing");
                    observations[^1] = (relative, before, null, evidence);
                    if (flushToDisk && RetryOnInterrupted(() => StateNative.fsync(child.FileDescriptor)) != 0)
                        throw new IOException(LastError("staged file durability barrier failed"));
                    token.ThrowIfCancellationRequested();
                    if (!Matches(opened, ReadStat(child, buffer.Pointer))) throw new IOException("payload file changed during comparison");
                }
            }
            // File writes do not necessarily change their parent directory.
            // Recheck every observed entry relative to the still-held root,
            // including closed descendant frames, before publishing hashes.
            var knownDirectories = observations.Where(item => item.Identity.IsDirectory)
                .ToDictionary(item => item.Path, item => item.Identity, StringComparer.Ordinal);
            foreach (var observation in observations)
            {
                token.ThrowIfCancellationRequested();
                var parts = observation.Path.Split('/');
                using var heldParent = OpenPayloadParent(root, parts[..^1], knownDirectories, rootBefore, buffer.Pointer, token);
                if (!TryReadStatAt(heldParent, parts[^1], buffer.Pointer, out var actual, out _)
                    || !Matches(observation.Identity, actual))
                    throw new IOException("payload entry changed before snapshot completion");
                if (observation.FileEvidence is { } expectedFile)
                {
                    using var file = OpenPayloadFile(heldParent, parts[^1]);
                    if (!Matches(observation.Identity, ReadStat(file, buffer.Pointer)))
                        throw new IOException("payload file changed before completion verification");
                    MakeVerifiedRegularFileBlocking(file, token);
                    var duplicate = DupWithRetry(file.FileDescriptor);
                    if (duplicate < 0) throw new IOException("duplicate payload file failed");
                    using var stream = new FileStream(new SafeFileHandle(new IntPtr(duplicate), ownsHandle: true), FileAccess.Read);
                    SecurePayloadWalker.VerifyContent(stream, expectedFile, token);
                    if (!Matches(observation.Identity, ReadStat(file, buffer.Pointer)))
                        throw new IOException("payload file changed during completion verification");
                }
                if (observation.LinkHash is { } expectedLink)
                {
                    var bytes = new byte[32 * 1024];
                    var count = ReadLinkAtWithRetry(heldParent.FileDescriptor, parts[^1], bytes);
                    if (count < 0 || count >= bytes.Length
                        || expectedLink != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(0, (int)count))))
                        throw new IOException("payload link changed before snapshot completion");
                }
            }
            if (!Matches(rootBefore, ReadStat(root, buffer.Pointer)))
                throw new IOException("payload root changed before snapshot completion");
            if (!PathIdentity.Equals(ReadFinalPath(root), canonical))
                throw new IOException("payload root location changed before snapshot completion");
            return new NativePayloadRoot(ToSecureIdentity(rootBefore, canonical), (int)(rootBefore.Mode & 0xFFF));
        }
        finally { while (frames.Count > 0) frames.Pop().Frame.Dispose(); }
    }

    // Keep O_NONBLOCK during open so an unexpected FIFO cannot block admission.
    // Only clear it after validating the type and identity of the owned handle.
    private static void MakeVerifiedRegularFileBlocking(SafeUnixHandle handle, CancellationToken token)
    {
        const int getFileStatus = 3;
        const int setFileStatus = 4;
        var nonBlocking = OperatingSystem.IsMacOS() ? MacNonBlocking : LinuxOpenFlags.NonBlocking;
        var flags = RetryOnInterrupted(() =>
        {
            token.ThrowIfCancellationRequested();
            return FileControlWithValue(handle.FileDescriptor, getFileStatus, 0);
        });
        if (flags < 0) throw new IOException(LastError("read verified regular file status failed"));
        if ((flags & nonBlocking) != 0 && RetryOnInterrupted(() =>
        {
            token.ThrowIfCancellationRequested();
            return FileControlWithValue(handle.FileDescriptor, setFileStatus, flags & ~nonBlocking);
        }) != 0)
            throw new IOException(LastError("set verified regular file status failed"));
    }

    private static int FileControlWithValue(int descriptor, int command, int value) => OperatingSystem.IsMacOS()
        ? UnixNative.fcntl_with_value_macos(descriptor, command, 0, 0, 0, 0, 0, 0, value)
        : UnixNative.fcntl_linux(descriptor, command, value);

    private static SafeUnixHandle OpenPayloadFile(SafeUnixHandle directory, string name)
    {
        var flags = OperatingSystem.IsMacOS()
            ? 0x00000100 | 0x01000000 | MacNonBlocking
            : LinuxOpenFlags.NoFollow | LinuxOpenFlags.CloseOnExec | LinuxOpenFlags.NonBlocking;
        int descriptor;
        if (OperatingSystem.IsLinux())
        {
            var how = new OpenHow
            {
                Flags = (ulong)flags,
                Resolve = UnixConstants.ResolveNoCrossDevice | UnixConstants.ResolveBeneath | UnixConstants.ResolveNoSymlinks
            };
            descriptor = checked((int)OpenAt2WithRetry(UnixConstants.OpenAt2SystemCall,
                directory.FileDescriptor, name, ref how, (nuint)Marshal.SizeOf<OpenHow>()));
        }
        else descriptor = OpenAtWithRetry(directory.FileDescriptor, name, flags);
        return CreateHandle(descriptor, "open payload file failed");
    }

    private static SafeUnixHandle OpenPayloadParent(SafeUnixHandle root, string[] parts,
        IReadOnlyDictionary<string, NativeStat> known, NativeStat rootBefore, IntPtr buffer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = CreateHandle(DupWithRetry(root.FileDescriptor), "duplicate payload root failed");
        try
        {
            if (!Matches(rootBefore, ReadStat(current, buffer))) throw new IOException("payload root changed");
            var relative = "";
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                var next = OpenDirectoryAt(current, part, refuseNestedMount: true);
                try
                {
                    relative += relative.Length == 0 ? part : "/" + part;
                    if (!known.TryGetValue(relative, out var expected) || !Matches(expected, ReadStat(next, buffer)))
                        throw new IOException("payload ancestor changed before snapshot completion");
                }
                catch { next.Dispose(); throw; }
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    private static nint ReadLinkAtWithRetry(int directory, string name, byte[] buffer)
    {
        for (var attempt = 0; attempt < MaxInterruptedAttempts; attempt++)
        {
            var result = UnixNative.readlinkat(directory, name, buffer, (nuint)buffer.Length);
            if (result >= 0 || Marshal.GetLastPInvokeError() != UnixConstants.Interrupted) return result;
        }
        return -1;
    }

    public bool TryCaptureIdentity(
        string path,
        out SecureFileIdentity identity,
        out string? error)
    {
        identity = default;
        error = null;
        try
        {
            using var statBuffer = new StatBuffer();
            var fullPath = Path.GetFullPath(path);
            var name = Path.GetFileName(fullPath);
            var parentPath = Path.GetDirectoryName(fullPath)
                ?? throw new IOException($"path '{path}' has no parent directory");
            if (string.IsNullOrEmpty(name))
            {
                throw new IOException($"path '{path}' has no final entry name");
            }

            var resolvedParent = RealPath(parentPath);
            using var handle = OpenAbsoluteDirectory(
                Path.Combine(resolvedParent, name),
                out var parent,
                out _);
            using (parent)
            {
                var stat = ReadStat(handle, statBuffer.Pointer);
                var canonicalPath = ReadFinalPath(handle);
                identity = new SecureFileIdentity(
                    stat.Device,
                    stat.Inode,
                    0,
                    canonicalPath,
                    IsDirectory: stat.IsDirectory,
                    IsReparsePoint: stat.IsSymlink,
                    stat.ChangeTimeSeconds,
                    stat.ChangeTimeNanoseconds);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryCaptureDirectoryValidation(
        string path,
        out SecureDirectoryValidationSnapshot snapshot,
        out string? error,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        snapshot = default;
        error = null;
        try
        {
            using var statBuffer = new StatBuffer();
            var fullPath = Path.GetFullPath(path);
            var name = Path.GetFileName(fullPath);
            var parentPath = Path.GetDirectoryName(fullPath)
                ?? throw new IOException($"path '{path}' has no parent directory");
            if (string.IsNullOrEmpty(name))
            {
                throw new IOException($"path '{path}' has no final entry name");
            }

            var resolvedParent = RealPath(parentPath);
            using var handle = OpenAbsoluteDirectory(
                Path.Combine(resolvedParent, name),
                out var parent,
                out _);
            using (parent)
            {
                snapshot = CaptureDirectoryValidation(handle, path, statBuffer);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryCaptureDirectoryValidationWithinRoot(
        string rootPath,
        string path,
        out SecureRootedDirectoryValidationSnapshot snapshot,
        out string? error,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        snapshot = default;
        error = null;
        try
        {
            using var statBuffer = new StatBuffer();
            var components = GetRelativeComponents(rootPath, path);
            using var root = OpenDirectory(RealPath(rootPath));
            var rootBefore = ReadStat(root, statBuffer.Pointer);
            _rootIdentityCapturedForTests?.Invoke();
            using var target = OpenRelativeDirectory(
                root,
                components,
                rootBefore.Device,
                statBuffer.Pointer);
            var directory = CaptureDirectoryValidation(target, path, statBuffer);
            var rootIdentity = CaptureStableRootIdentity(
                root,
                rootBefore,
                statBuffer);
            snapshot = new SecureRootedDirectoryValidationSnapshot(
                rootIdentity,
                directory);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryCaptureLinkIdentity(
        string path,
        out SecureLinkIdentity identity,
        out string? error) =>
        TryCaptureLink(path, inspectTarget: false, out identity, out _, out error);

    public bool TryCaptureLinkValidation(
        string path,
        out SecureLinkValidationSnapshot snapshot,
        out string? error)
    {
        snapshot = default;
        if (!TryCaptureLink(
                path,
                inspectTarget: true,
                out var identity,
                out var isBroken,
                out error))
        {
            return false;
        }
        snapshot = new SecureLinkValidationSnapshot(identity, isBroken);
        return true;
    }

    private bool TryCaptureLink(
        string path,
        bool inspectTarget,
        out SecureLinkIdentity identity,
        out bool isBroken,
        out string? error)
    {
        identity = default;
        isBroken = false;
        error = null;
        try
        {
            using var statBuffer = new StatBuffer();
            var fullPath = Path.GetFullPath(path);
            var name = Path.GetFileName(fullPath);
            var parentPath = Path.GetDirectoryName(fullPath)
                ?? throw new IOException($"path '{path}' has no parent directory");
            if (string.IsNullOrEmpty(name))
            {
                throw new IOException($"path '{path}' has no final entry name");
            }

            var resolvedParent = RealPath(parentPath);
            using var parent = OpenDirectory(resolvedParent);
            (identity, isBroken) = CaptureLink(
                parent,
                name,
                path,
                inspectTarget,
                statBuffer);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryCaptureLinkValidationWithinRoot(
        string rootPath,
        string path,
        out SecureRootedLinkValidationSnapshot snapshot,
        out string? error)
    {
        snapshot = default;
        error = null;
        try
        {
            using var statBuffer = new StatBuffer();
            var components = GetRelativeComponents(rootPath, path);
            var name = components[^1];
            using var root = OpenDirectory(RealPath(rootPath));
            var rootBefore = ReadStat(root, statBuffer.Pointer);
            _rootIdentityCapturedForTests?.Invoke();
            using var ownedParent = OpenRelativeParent(
                root,
                components,
                rootBefore.Device,
                statBuffer.Pointer);
            var parent = ownedParent ?? root;
            var (identity, isBroken) = CaptureLink(
                parent,
                name,
                path,
                inspectTarget: true,
                statBuffer);
            var rootIdentity = CaptureStableRootIdentity(
                root,
                rootBefore,
                statBuffer);
            snapshot = new SecureRootedLinkValidationSnapshot(
                rootIdentity,
                new SecureLinkValidationSnapshot(identity, isBroken));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryCanonicalizePath(
        string path,
        out string canonicalPath,
        out string? error)
    {
        try
        {
            var resolvedPath = RealPath(path);
            using var handle = OpenDirectory(resolvedPath);
            canonicalPath = ReadFinalPath(handle);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            canonicalPath = string.Empty;
            error = ex.Message;
            return false;
        }
    }

    private SecureDirectoryValidationSnapshot CaptureDirectoryValidation(
        SafeUnixHandle handle,
        string displayPath,
        StatBuffer statBuffer)
    {
        var before = ReadStat(handle, statBuffer.Pointer);
        if (!before.IsDirectory || before.IsSymlink)
        {
            throw new IOException(
                $"'{displayPath}' is no longer a non-link directory");
        }
        _directoryIdentityCapturedForTests?.Invoke();

        var hasSkill = TryReadFollowedStatAt(
            handle,
            LocalSkillScanner.SkillFileName,
            statBuffer.Pointer,
            out var skillStat,
            out var skillError)
            ? !skillStat.IsDirectory
            : skillError is null
                ? false
                : throw new IOException(skillError);
        var hasGit = EntryExistsWithoutFollowing(handle, ".git", statBuffer.Pointer);
        var isEmpty = IsDirectoryEmpty(handle, out var enumerationError);
        if (enumerationError is not null) throw new IOException(enumerationError);

        var canonicalPath = ReadFinalPath(handle);
        var after = ReadStat(handle, statBuffer.Pointer);
        if (!Matches(before, after))
        {
            throw new IOException(
                "selected directory changed during policy inspection");
        }
        return new SecureDirectoryValidationSnapshot(
            ToSecureIdentity(after, canonicalPath),
            hasSkill,
            hasGit,
            isEmpty);
    }

    private (SecureLinkIdentity Identity, bool IsBroken) CaptureLink(
        SafeUnixHandle parent,
        string name,
        string displayPath,
        bool inspectTarget,
        StatBuffer statBuffer)
    {
        var parentStat = ReadStat(parent, statBuffer.Pointer);
        if (!TryReadStatAt(parent, name, statBuffer.Pointer,
                out var linkStat, out var statError))
        {
            throw new IOException(statError);
        }
        if (!linkStat.IsSymlink)
        {
            throw new IOException($"'{displayPath}' is no longer a symlink");
        }

        var isBroken = false;
        if (inspectTarget)
        {
            isBroken = !TryReadFollowedStatAt(
                parent,
                name,
                statBuffer.Pointer,
                out _,
                out var targetError);
            if (targetError is not null) throw new IOException(targetError);
            _linkTargetObservedForTests?.Invoke();
            if (!TryReadStatAt(parent, name, statBuffer.Pointer,
                    out var linkAfter, out statError)
                || !Matches(linkStat, linkAfter))
            {
                throw new IOException(
                    statError ?? "link changed during target inspection");
            }
        }

        var canonicalParent = ReadFinalPath(parent);
        var parentAfter = ReadStat(parent, statBuffer.Pointer);
        if (!Matches(parentStat, parentAfter))
        {
            throw new IOException("link parent changed during identity capture");
        }
        var canonicalLink = Path.Combine(canonicalParent, name);
        return (new SecureLinkIdentity(
            ToSecureIdentity(parentAfter, canonicalParent),
            ToSecureIdentity(linkStat, canonicalLink),
            name), isBroken);
    }

    private static SecureFileIdentity CaptureStableRootIdentity(
        SafeUnixHandle root,
        NativeStat before,
        StatBuffer statBuffer)
    {
        var canonicalRoot = ReadFinalPath(root);
        var after = ReadStat(root, statBuffer.Pointer);
        if (!Matches(before, after))
        {
            throw new IOException("scan root changed during validation");
        }
        return ToSecureIdentity(after, canonicalRoot);
    }

    private static string[] GetRelativeComponents(string rootPath, string path)
    {
        var root = Path.GetFullPath(rootPath);
        var target = Path.GetFullPath(path);
        if (!PathResolver.IsInside(target, root)
            || PathIdentity.Equals(target, root))
        {
            throw new IOException(
                $"target '{target}' is not a child of scan root '{root}'");
        }

        var relative = Path.GetRelativePath(root, target);
        var components = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (components.Length == 0
            || components.Any(component => component is "." or ".."))
        {
            throw new IOException("refusing an invalid scan-root-relative path");
        }
        return components;
    }

    private static SafeUnixHandle OpenRelativeDirectory(
        SafeUnixHandle root,
        IReadOnlyList<string> components,
        ulong rootDevice,
        IntPtr statBuffer)
    {
        SafeUnixHandle? current = null;
        try
        {
            for (var index = 0; index < components.Count; index++)
            {
                var parent = current ?? root;
                var next = OpenRootBoundDirectoryAt(
                    parent,
                    components[index],
                    rootDevice,
                    statBuffer,
                    followFinalComponent: index < components.Count - 1);
                current?.Dispose();
                current = next;
            }
            return current
                ?? throw new IOException("scan-root-relative target is empty");
        }
        catch
        {
            current?.Dispose();
            throw;
        }
    }

    private static SafeUnixHandle? OpenRelativeParent(
        SafeUnixHandle root,
        IReadOnlyList<string> components,
        ulong rootDevice,
        IntPtr statBuffer)
    {
        if (components.Count == 1) return null;

        SafeUnixHandle? current = null;
        try
        {
            for (var index = 0; index < components.Count - 1; index++)
            {
                var parent = current ?? root;
                var next = OpenRootBoundDirectoryAt(
                    parent,
                    components[index],
                    rootDevice,
                    statBuffer,
                    followFinalComponent: true);
                current?.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current?.Dispose();
            throw;
        }
    }

    private static SafeUnixHandle OpenRootBoundDirectoryAt(
        SafeUnixHandle parent,
        string name,
        ulong rootDevice,
        IntPtr statBuffer,
        bool followFinalComponent)
    {
        var child = OpenDirectoryAt(
            parent,
            name,
            refuseNestedMount: true,
            followFinalComponent: followFinalComponent);
        try
        {
            var childStat = ReadStat(child, statBuffer);
            if (!IsSameDevice(rootDevice, childStat.Device))
            {
                throw new IOException(
                    "scan-root-relative path crosses a filesystem mount boundary");
            }
            return child;
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    internal static bool IsSameDevice(ulong rootDevice, ulong childDevice) =>
        rootDevice == childDevice;

    public void RemoveTree(
        string path,
        SecureFileIdentity expectedIdentity,
        bool requireEmptyDirectory,
        int maxDepth,
        Action<string> entryObserved,
        Action<string, bool> entryDeleting,
        Action<string, bool> entryDeleted,
        Action<string, string> failure,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var canonicalPath = expectedIdentity.CanonicalPath;

        SafeUnixHandle? target = null;
        SafeUnixHandle? parent = null;
        var frames = new Stack<DirectoryFrame>();
        using var statBuffer = new StatBuffer();
        try
        {
            target = OpenAbsoluteDirectory(canonicalPath, out parent, out var targetName);
            var targetStat = ReadStat(target, statBuffer.Pointer);
            if (!Matches(expectedIdentity, targetStat))
            {
                failure(path, "selected target identity changed after validation");
                return;
            }
            if (!targetStat.IsDirectory || targetStat.IsSymlink)
            {
                failure(path, "selected target is no longer a non-link directory");
                return;
            }

            frames.Push(new DirectoryFrame(
                target,
                parent,
                targetName,
                canonicalPath,
                depth: 0,
                ownsParent: true));
            target = null;
            parent = null;

            while (frames.TryPeek(out var frame))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (frame.TryReadNext(out var child, out var enumerationError))
                {
                    if (child is null) continue;
                    if (requireEmptyDirectory && frame.Depth == 0)
                    {
                        failure(frame.DisplayPath,
                            "validated empty directory is no longer empty");
                        return;
                    }
                    var childPath = Path.Combine(frame.DisplayPath, child.Value.Name);
                    entryObserved(childPath);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!TryReadStatAt(frame.Directory, child.Value.Name, statBuffer.Pointer,
                            out var childStat, out var statError))
                    {
                        failure(childPath, statError!);
                        frame.PreventDelete();
                        continue;
                    }
                    if (child.Value.Inode != 0 && child.Value.Inode != childStat.Inode)
                    {
                        failure(childPath, "entry identity changed during removal");
                        frame.PreventDelete();
                        continue;
                    }

                    if (childStat.IsDirectory && !childStat.IsSymlink)
                    {
                        if (frame.Depth >= maxDepth)
                        {
                            failure(childPath,
                                $"directory nesting exceeds the safety limit of {maxDepth}");
                            frame.PreventDelete();
                            continue;
                        }
                        if (childStat.Device != targetStat.Device)
                        {
                            failure(childPath, "cross-filesystem mount traversal refused");
                            frame.PreventDelete();
                            continue;
                        }

                        SafeUnixHandle? childHandle = null;
                        try
                        {
                            childHandle = OpenDirectoryAt(
                                frame.Directory,
                                child.Value.Name,
                                refuseNestedMount: true);
                            var openedStat = ReadStat(childHandle, statBuffer.Pointer);
                            if (!Matches(childStat, openedStat))
                            {
                                failure(childPath, "directory identity changed before it could be opened");
                                frame.PreventDelete();
                                continue;
                            }

                            frames.Push(new DirectoryFrame(
                                childHandle,
                                frame.Directory,
                                child.Value.Name,
                                childPath,
                                frame.Depth + 1,
                                ownsParent: false));
                            childHandle = null;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            failure(childPath, ex.Message);
                            frame.PreventDelete();
                        }
                        finally
                        {
                            childHandle?.Dispose();
                        }
                        continue;
                    }

                    if (!TryReadStatAt(frame.Directory, child.Value.Name, statBuffer.Pointer,
                            out var beforeDelete, out statError)
                        || !Matches(childStat, beforeDelete))
                    {
                        failure(childPath, statError ?? "entry identity changed before deletion");
                        frame.PreventDelete();
                        continue;
                    }

                    entryDeleting(childPath, false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (UnlinkAtWithRetry(
                            frame.Directory.FileDescriptor,
                            child.Value.Name,
                            flags: 0,
                            cancellationToken) != 0)
                    {
                        failure(childPath, LastError("delete failed"));
                        frame.PreventDelete();
                        continue;
                    }
                    entryDeleted(childPath, false);
                    continue;
                }

                if (enumerationError is not null)
                {
                    failure(frame.DisplayPath, enumerationError);
                    frame.PreventDelete();
                }

                frames.Pop();
                try
                {
                    if (frame.CanDelete)
                    {
                        var openedBeforeDelete = ReadStat(
                            frame.Directory,
                            statBuffer.Pointer);
                        if (!TryReadStatAt(frame.Parent, frame.Name, statBuffer.Pointer,
                                out var beforeDelete, out var statError)
                            || !Matches(openedBeforeDelete, beforeDelete))
                        {
                            failure(frame.DisplayPath,
                                statError ?? "directory identity changed before deletion");
                        }
                        else
                        {
                            entryDeleting(frame.DisplayPath, true);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (UnlinkAtWithRetry(
                                    frame.Parent.FileDescriptor,
                                    frame.Name,
                                    UnixConstants.RemoveDirectoryFlag,
                                    cancellationToken) != 0)
                            {
                                failure(frame.DisplayPath, LastError("delete directory failed"));
                            }
                            else
                            {
                                entryDeleted(frame.DisplayPath, true);
                            }
                        }
                    }
                }
                finally
                {
                    frame.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure(path, ex.Message);
        }
        finally
        {
            while (frames.Count > 0) frames.Pop().Dispose();
            target?.Dispose();
            parent?.Dispose();
        }
    }

    public void RemoveLink(
        string path,
        SecureLinkIdentity expectedIdentity,
        Action<string, bool> entryDeleting,
        Action<string, bool> entryDeleted,
        Action<string, string> failure,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SafeUnixHandle? parent = null;
        using var statBuffer = new StatBuffer();
        try
        {
            parent = OpenDirectory(expectedIdentity.ParentIdentity.CanonicalPath);
            var parentStat = ReadStat(parent, statBuffer.Pointer);
            if (!Matches(expectedIdentity.ParentIdentity, parentStat))
            {
                failure(path, "link parent identity changed after validation");
                return;
            }
            if (!TryReadStatAt(parent, expectedIdentity.Name, statBuffer.Pointer,
                    out var identity, out var statError))
            {
                failure(path, statError!);
                return;
            }
            if (!Matches(expectedIdentity.LinkIdentity, identity)
                || !identity.IsSymlink)
            {
                failure(path, "link identity changed after validation");
                return;
            }
            entryDeleting(path, false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadStatAt(parent, expectedIdentity.Name, statBuffer.Pointer,
                    out var beforeDelete, out statError)
                || !Matches(expectedIdentity.LinkIdentity, beforeDelete))
            {
                failure(path, statError ?? "link identity changed before deletion");
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (UnlinkAtWithRetry(
                    parent.FileDescriptor,
                    expectedIdentity.Name,
                    flags: 0,
                    cancellationToken) != 0)
            {
                failure(path, LastError("unlink failed"));
                return;
            }
            entryDeleted(path, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure(path, ex.Message);
        }
        finally
        {
            parent?.Dispose();
        }
    }

    private static SecureFileIdentity ToSecureIdentity(
        NativeStat stat,
        string canonicalPath) => new(
            stat.Device,
            stat.Inode,
            0,
            canonicalPath,
            stat.IsDirectory,
            stat.IsSymlink,
            stat.ChangeTimeSeconds,
            stat.ChangeTimeNanoseconds);

    private static SafeUnixHandle OpenAbsoluteDirectory(
        string path,
        out SafeUnixHandle parent,
        out string name)
    {
        parent = OpenAbsoluteParent(path, out name);
        try
        {
            return OpenDirectoryAt(parent, name, refuseNestedMount: false);
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    private static SafeUnixHandle OpenAbsoluteParent(string path, out string name)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)
            ?? throw new IOException($"path '{path}' has no filesystem root");
        var relative = Path.GetRelativePath(root, fullPath);
        var components = relative.Split(Path.DirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        if (components.Length == 0)
        {
            throw new IOException("refusing to remove a filesystem root");
        }

        var current = OpenDirectory(root);
        try
        {
            for (var i = 0; i < components.Length - 1; i++)
            {
                var next = OpenDirectoryAt(
                    current,
                    components[i],
                    refuseNestedMount: false);
                current.Dispose();
                current = next;
            }
            name = components[^1];
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static SafeUnixHandle OpenDirectory(string path)
    {
        var fd = OpenWithRetry(path, UnixConstants.DirectoryOpenFlags);
        return CreateHandle(fd, $"open directory '{path}' failed");
    }

    private static SafeUnixHandle OpenDirectoryAt(
        SafeUnixHandle parent,
        string name,
        bool refuseNestedMount,
        bool followFinalComponent = false)
    {
        var openFlags = followFinalComponent
            ? UnixConstants.DirectoryFollowOpenFlags
            : UnixConstants.DirectoryOpenFlags;
        int fd;
        if (OperatingSystem.IsLinux() && refuseNestedMount)
        {
            var how = new OpenHow
            {
                Flags = unchecked((ulong)openFlags),
                Resolve = UnixConstants.ResolveBeneath
                    | UnixConstants.ResolveNoSymlinks
                    | UnixConstants.ResolveNoCrossDevice,
            };
            fd = checked((int)OpenAt2WithRetry(
                UnixConstants.OpenAt2SystemCall,
                parent.FileDescriptor,
                name,
                ref how,
                (nuint)Marshal.SizeOf<OpenHow>()));
        }
        else
        {
            fd = OpenAtWithRetry(
                parent.FileDescriptor,
                name,
                openFlags);
        }
        return CreateHandle(fd, $"open directory entry '{name}' failed");
    }

    private static SafeUnixHandle CreateHandle(int fd, string detail)
    {
        if (fd < 0) throw new IOException($"{detail}: {LastErrorMessage()}");
        return new SafeUnixHandle(fd);
    }

    private static string RealPath(string path)
    {
        var result = UnixNative.realpath(path, IntPtr.Zero);
        if (result == IntPtr.Zero)
        {
            throw new IOException($"resolve '{path}' failed: {LastErrorMessage()}");
        }
        try
        {
            return Marshal.PtrToStringUTF8(result)
                ?? throw new IOException($"resolve '{path}' returned an invalid path");
        }
        finally
        {
            UnixNative.free(result);
        }
    }

    private static string ReadFinalPath(SafeUnixHandle handle)
    {
        if (OperatingSystem.IsMacOS())
        {
            var attributes = new MacAttributeList
            {
                BitmapCount = UnixConstants.AttributeBitmapCount,
                CommonAttributes = UnixConstants.AttributeCommonFullPath,
            };
            var buffer = new byte[MacAttributeBufferCapacity];
            if (FGetAttrListWithRetry(
                    handle.FileDescriptor,
                    ref attributes,
                    buffer,
                    checked((nuint)buffer.Length),
                    options: 0) != 0)
            {
                throw new IOException(
                    $"resolve opened entry path failed: {LastErrorMessage()}");
            }

            const int lengthFieldOffset = 0;
            const int referenceOffset = sizeof(uint);
            const int referenceSize = sizeof(int) + sizeof(uint);
            var returnedLength = BitConverter.ToUInt32(buffer, lengthFieldOffset);
            var dataOffset = BitConverter.ToInt32(buffer, referenceOffset);
            var dataLength = BitConverter.ToUInt32(
                buffer,
                referenceOffset + sizeof(int));
            var dataStart = referenceOffset + (long)dataOffset;
            var dataEnd = dataStart + dataLength;
            if (returnedLength > buffer.Length
                || returnedLength < referenceOffset + referenceSize
                || dataStart < referenceOffset + referenceSize
                || dataLength <= 1
                || dataEnd > returnedLength
                || dataEnd > buffer.Length
                || buffer[checked((int)dataEnd - 1)] != 0)
            {
                throw new IOException("resolve opened entry returned an invalid path");
            }

            var path = Encoding.UTF8.GetString(
                buffer,
                checked((int)dataStart),
                checked((int)dataLength - 1));
            return Path.GetFullPath(path);
        }

        var descriptorPath = $"/proc/thread-self/fd/{handle.FileDescriptor}";
        var capacity = InitialLinuxFinalPathCapacity;
        while (capacity <= MaxLinuxFinalPathCapacity)
        {
            var buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                var length = ReadLinkWithRetry(
                    descriptorPath,
                    buffer,
                    checked((nuint)capacity));
                if (length < 0)
                {
                    throw new IOException(
                        $"resolve opened entry path failed: {LastErrorMessage()}");
                }
                if (length < capacity)
                {
                    var path = Marshal.PtrToStringUTF8(buffer, checked((int)length))
                        ?? throw new IOException(
                            "resolve opened entry returned an invalid path");
                    if (path.EndsWith(LinuxDeletedPathSuffix, StringComparison.Ordinal)
                        && !LinuxFinalPathNamesOpenedEntry(handle, path))
                    {
                        throw new IOException(
                            "opened entry was unlinked or replaced while its identity was captured");
                    }
                    return Path.GetFullPath(path);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            capacity = checked(capacity * 2);
        }

        throw new IOException(
            $"resolved opened entry path exceeds {MaxLinuxFinalPathCapacity} bytes");
    }

    private static bool LinuxFinalPathNamesOpenedEntry(
        SafeUnixHandle handle,
        string path)
    {
        using var statBuffer = new StatBuffer();
        var before = ReadStat(handle, statBuffer.Pointer);
        if (FStatAtWithRetry(
                UnixConstants.CurrentWorkingDirectory,
                path,
                statBuffer.Pointer,
                UnixConstants.NoFollowFlag) != 0)
        {
            var nativeError = Marshal.GetLastPInvokeError();
            if (nativeError is 2 or 20) return false;
            throw new IOException(
                $"verify opened entry path failed: "
                + new Win32Exception(nativeError).Message);
        }

        var named = ParseStat(statBuffer.Pointer);
        var after = ReadStat(handle, statBuffer.Pointer);
        return Matches(before, named) && Matches(before, after);
    }

    private static NativeStat ReadStat(SafeUnixHandle handle, IntPtr buffer)
    {
        if (FStatWithRetry(handle.FileDescriptor, buffer) != 0)
        {
            throw new IOException($"inspect opened entry failed: {LastErrorMessage()}");
        }
        return ParseStat(buffer);
    }

    private static bool EntryExistsWithoutFollowing(SafeUnixHandle parent, string name, IntPtr buffer)
    {
        if (FStatAtWithRetry(parent.FileDescriptor, name, buffer, UnixConstants.NoFollowFlag) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == 2) return false;
        throw new IOException($"inspect metadata entry failed: {new Win32Exception(error).Message}");
    }

    private static bool TryReadStatAt(
        SafeUnixHandle parent,
        string name,
        IntPtr buffer,
        out NativeStat stat,
        out string? error)
    {
        if (FStatAtWithRetry(
                parent.FileDescriptor,
                name,
                buffer,
                UnixConstants.NoFollowFlag) != 0)
        {
            stat = default;
            error = $"inspect entry failed: {LastErrorMessage()}";
            return false;
        }
        stat = ParseStat(buffer);
        error = null;
        return true;
    }

    private static bool TryReadFollowedStatAt(
        SafeUnixHandle parent,
        string name,
        IntPtr buffer,
        out NativeStat stat,
        out string? error)
    {
        if (FStatAtWithRetry(parent.FileDescriptor, name, buffer, flags: 0) == 0)
        {
            stat = ParseStat(buffer);
            error = null;
            return true;
        }

        var nativeError = Marshal.GetLastPInvokeError();
        stat = default;
        if (nativeError is 2 or 20)
        {
            error = null;
            return false;
        }
        error = $"inspect followed entry failed: {new Win32Exception(nativeError).Message}";
        return false;
    }

    private static bool IsDirectoryEmpty(SafeUnixHandle directory, out string? error)
    {
        SafeUnixHandle cursor;
        try { cursor = OpenDirectoryAt(directory, ".", refuseNestedMount: false); }
        catch (IOException ex) { error = ex.Message; return false; }
        using var ownedCursor = cursor;
        var stream = UnixNative.fdopendir(cursor.FileDescriptor);
        if (stream == IntPtr.Zero)
        {
            error = LastError("open directory stream failed");
            return false;
        }
        cursor.SetHandleAsInvalid();
        try
        {
            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                var nativeEntry = ReadDirectoryWithRetry(stream);
                if (nativeEntry == IntPtr.Zero)
                {
                    var nativeError = Marshal.GetLastPInvokeError();
                    error = nativeError == 0
                        ? null
                        : new Win32Exception(nativeError).Message;
                    return nativeError == 0;
                }
                string? name;
                if (OperatingSystem.IsMacOS())
                {
                    var length = unchecked((ushort)Marshal.ReadInt16(nativeEntry, 18));
                    name = Marshal.PtrToStringUTF8(IntPtr.Add(nativeEntry, 21), length);
                }
                else
                {
                    name = Marshal.PtrToStringUTF8(IntPtr.Add(nativeEntry, 19));
                }
                if (!string.IsNullOrEmpty(name) && name is not "." and not "..")
                {
                    error = null;
                    return false;
                }
            }
        }
        finally
        {
            UnixNative.closedir(stream);
        }
    }

    private static NativeStat ParseStat(IntPtr buffer)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (!IsMacPlatformSupported(
                    RuntimeInformation.ProcessArchitecture,
                    BitConverter.IsLittleEndian))
            {
                throw new PlatformNotSupportedException(
                    $"The native stat layout for {RuntimeInformation.OSDescription} "
                    + $"({RuntimeInformation.ProcessArchitecture}) is not supported.");
            }
            var device = unchecked((uint)Marshal.ReadInt32(buffer, 0));
            var mode = unchecked((ushort)Marshal.ReadInt16(buffer, 4));
            var inode = unchecked((ulong)Marshal.ReadInt64(buffer, 8));
            var changeTimeSeconds = Marshal.ReadInt64(buffer, 64);
            var changeTimeNanoseconds = Marshal.ReadInt64(buffer, 72);
            return new NativeStat(
                device,
                inode,
                mode,
                changeTimeSeconds,
                changeTimeNanoseconds);
        }

        if (!OperatingSystem.IsLinux()
            || !TryGetLinuxStatLayout(
                RuntimeInformation.ProcessArchitecture,
                BitConverter.IsLittleEndian,
                out var layout))
        {
            throw new PlatformNotSupportedException(
                $"The native stat layout for {RuntimeInformation.OSDescription} "
                + $"({RuntimeInformation.ProcessArchitecture}) is not supported.");
        }

        return new NativeStat(
            unchecked((ulong)Marshal.ReadInt64(buffer, layout.DeviceOffset)),
            unchecked((ulong)Marshal.ReadInt64(buffer, layout.InodeOffset)),
            unchecked((uint)Marshal.ReadInt32(buffer, layout.ModeOffset)),
            Marshal.ReadInt64(buffer, layout.ChangeTimeSecondsOffset),
            Marshal.ReadInt64(buffer, layout.ChangeTimeNanosecondsOffset));
    }

    internal static bool TryGetLinuxStatLayout(
        Architecture architecture,
        bool isLittleEndian,
        out LinuxStatLayout layout)
    {
        // .NET's supported Linux x64 and ARM64 targets use the libc ABI layouts
        // below. Refuse unknown architectures and endianness rather than reading
        // an unverified field from the native buffer.
        layout = (architecture, isLittleEndian) switch
        {
            (Architecture.X64, true) => new LinuxStatLayout(0, 8, 24, 104, 112),
            (Architecture.Arm64, true) => new LinuxStatLayout(0, 8, 16, 104, 112),
            _ => default,
        };
        return layout != default;
    }

    internal static bool IsLinuxPlatformSupported(
        Architecture architecture,
        bool isLittleEndian,
        bool openAt2Available) =>
        openAt2Available
        && TryGetLinuxStatLayout(architecture, isLittleEndian, out _);

    internal static bool IsMacPlatformSupported(
        Architecture architecture,
        bool isLittleEndian) =>
        architecture == Architecture.Arm64 && isLittleEndian;

    private static PlatformSupport DetectCurrentPlatformSupport()
    {
        if (OperatingSystem.IsMacOS())
        {
            return IsMacPlatformSupported(
                RuntimeInformation.ProcessArchitecture,
                BitConverter.IsLittleEndian)
                ? new PlatformSupport(true, null, null)
                : new PlatformSupport(
                    false,
                    "secure removal on macOS requires a native ARM64 process; "
                    + "Intel and Rosetta processes expose a different inode ABI",
                    null);
        }

        if (!OperatingSystem.IsLinux())
        {
            return new PlatformSupport(
                false,
                "secure removal is supported only on Windows, Linux, and native ARM64 macOS",
                null);
        }

        var architecture = RuntimeInformation.ProcessArchitecture;
        var isLittleEndian = BitConverter.IsLittleEndian;
        if (!TryGetLinuxStatLayout(architecture, isLittleEndian, out _))
        {
            return new PlatformSupport(
                false,
                $"secure removal has no verified Linux stat ABI for {architecture} "
                + $"({(isLittleEndian ? "little" : "big")}-endian)",
                null);
        }

        var openAt2Available = ProbeOpenAt2(out var nativeError);
        return IsLinuxPlatformSupported(architecture, isLittleEndian, openAt2Available)
            ? new PlatformSupport(true, null, null)
            : new PlatformSupport(
                false,
                "secure removal requires Linux openat2 with RESOLVE_BENEATH, "
                + "RESOLVE_NO_SYMLINKS, and RESOLVE_NO_XDEV"
                + (nativeError is null
                    ? string.Empty
                    : $"; the capability probe failed with errno {nativeError}: "
                        + new Win32Exception(nativeError.Value).Message),
                nativeError);
    }

    private static bool ProbeOpenAt2(out int? nativeError)
    {
        nativeError = null;
        var rootDescriptor = OpenWithRetry(
            Path.DirectorySeparatorChar.ToString(),
            UnixConstants.DirectoryOpenFlags);
        if (rootDescriptor < 0)
        {
            nativeError = Marshal.GetLastPInvokeError();
            return false;
        }
        using var root = new SafeUnixHandle(rootDescriptor);
        var how = new OpenHow
        {
            Flags = unchecked((ulong)UnixConstants.DirectoryOpenFlags),
            Resolve = UnixConstants.ResolveBeneath
                | UnixConstants.ResolveNoSymlinks
                | UnixConstants.ResolveNoCrossDevice,
        };
        // Probe the exact descriptor-relative flags used during traversal, but
        // anchor them to the stable filesystem root rather than process CWD.
        var descriptor = OpenAt2WithRetry(
            UnixConstants.OpenAt2SystemCall,
            root.FileDescriptor,
            ".",
            ref how,
            (nuint)Marshal.SizeOf<OpenHow>());
        if (descriptor < 0 || descriptor > int.MaxValue)
        {
            nativeError = Marshal.GetLastPInvokeError();
            return false;
        }

        using var handle = new SafeUnixHandle(checked((int)descriptor));
        return true;
    }

    private static int OpenWithRetry(string path, int flags) =>
        RetryOnInterrupted(
            (Path: path, Flags: flags),
            static state => UnixNative.open(state.Path, state.Flags));

    private static int OpenAtWithRetry(int directory, string path, int flags) =>
        RetryOnInterrupted(
            (Directory: directory, Path: path, Flags: flags),
            static state => UnixNative.openat(
                state.Directory,
                state.Path,
                state.Flags));

    private static long OpenAt2WithRetry(
        long number,
        int directory,
        string path,
        ref OpenHow how,
        nuint size)
    {
        for (var attempt = 0; attempt < MaxInterruptedAttempts; attempt++)
        {
            var result = UnixNative.syscall(number, directory, path, ref how, size);
            if (result >= 0 || Marshal.GetLastPInvokeError() != UnixConstants.Interrupted)
            {
                return result;
            }
        }
        return -1;
    }

    private static int FStatWithRetry(int descriptor, IntPtr buffer) =>
        RetryOnInterrupted(
            (Descriptor: descriptor, Buffer: buffer),
            static state => UnixNative.fstat(state.Descriptor, state.Buffer));

    private static int FStatAtWithRetry(
        int directory,
        string path,
        IntPtr buffer,
        int flags) =>
        RetryOnInterrupted(
            (Directory: directory, Path: path, Buffer: buffer, Flags: flags),
            static state => UnixNative.fstatat(
                state.Directory,
                state.Path,
                state.Buffer,
                state.Flags));

    internal static int DupWithRetry(int descriptor)
    {
        if (!IsRegularFileInspectionSupported)
            throw new IOException("Native close-on-exec duplication has no verified ABI on this platform.");
        return RetryOnInterrupted(
            descriptor,
            static value => OperatingSystem.IsMacOS()
                ? UnixNative.fcntl_with_value_macos(value, 67, 0, 0, 0, 0, 0, 0, 0)
                : UnixNative.fcntl_linux(value, 1030, 0));
    }

    private static int FGetAttrListWithRetry(
        int descriptor,
        ref MacAttributeList attributes,
        byte[] buffer,
        nuint bufferSize,
        uint options)
    {
        for (var attempt = 0; attempt < MaxInterruptedAttempts; attempt++)
        {
            var result = UnixNative.fgetattrlist(
                descriptor,
                ref attributes,
                buffer,
                bufferSize,
                options);
            if (result >= 0 || Marshal.GetLastPInvokeError() != UnixConstants.Interrupted)
            {
                return result;
            }
        }
        return -1;
    }

    private static nint ReadLinkWithRetry(
        string path,
        IntPtr buffer,
        nuint bufferSize)
    {
        for (var attempt = 0; attempt < MaxInterruptedAttempts; attempt++)
        {
            var result = UnixNative.readlink(path, buffer, bufferSize);
            if (result >= 0 || Marshal.GetLastPInvokeError() != UnixConstants.Interrupted)
            {
                return result;
            }
        }
        return -1;
    }

    private static IntPtr ReadDirectoryWithRetry(IntPtr directory)
    {
        for (var attempt = 0; attempt < MaxInterruptedAttempts; attempt++)
        {
            Marshal.SetLastPInvokeError(0);
            var result = UnixNative.readdir(directory);
            if (result != IntPtr.Zero
                || Marshal.GetLastPInvokeError() != UnixConstants.Interrupted)
            {
                return result;
            }
        }
        return IntPtr.Zero;
    }

    private static int UnlinkAtWithRetry(
        int directory,
        string path,
        int flags,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxInterruptedAttempts; attempt++)
        {
            // Each retry is another destructive boundary, not a continuation
            // of the prior call, so cancellation must be checked every time.
            cancellationToken.ThrowIfCancellationRequested();
            var result = UnixNative.unlinkat(directory, path, flags);
            if (result == 0 || Marshal.GetLastPInvokeError() != UnixConstants.Interrupted)
            {
                return result;
            }
        }
        return -1;
    }

    internal static int RetryOnInterrupted(Func<int> syscall) =>
        RetryOnInterrupted(syscall, static callback => callback());

    private static int RetryOnInterrupted<TState>(
        TState state,
        Func<TState, int> syscall)
    {
        for (var attempt = 0; attempt < MaxInterruptedAttempts; attempt++)
        {
            var result = syscall(state);
            if (result >= 0 || Marshal.GetLastPInvokeError() != UnixConstants.Interrupted)
            {
                return result;
            }
        }
        return -1;
    }

    private static bool Matches(SecureFileIdentity expected, NativeStat actual) =>
        expected.Volume == actual.Device
        && expected.FileIdLow == actual.Inode
        && expected.FileIdHigh == 0
        && expected.IsDirectory == actual.IsDirectory
        && expected.IsReparsePoint == actual.IsSymlink
        && expected.ChangeTimeSeconds == actual.ChangeTimeSeconds
        && expected.ChangeTimeNanoseconds == actual.ChangeTimeNanoseconds;

    private static bool Matches(NativeStat expected, NativeStat actual) =>
        expected.Device == actual.Device
        && expected.Inode == actual.Inode
        && expected.FileType == actual.FileType
        && expected.ChangeTimeSeconds == actual.ChangeTimeSeconds
        && expected.ChangeTimeNanoseconds == actual.ChangeTimeNanoseconds;

    private static string LastError(string action) => $"{action}: {LastErrorMessage()}";

    private static string LastErrorMessage() =>
        new Win32Exception(Marshal.GetLastPInvokeError()).Message;

    private readonly record struct NativeStat(
        ulong Device,
        ulong Inode,
        uint Mode,
        long ChangeTimeSeconds,
        long ChangeTimeNanoseconds)
    {
        internal uint FileType => Mode & FileTypeMask;
        internal bool IsDirectory => FileType == DirectoryType;
        internal bool IsSymlink => FileType == SymlinkType;
    }

    internal readonly record struct LinuxStatLayout(
        int DeviceOffset,
        int InodeOffset,
        int ModeOffset,
        int ChangeTimeSecondsOffset,
        int ChangeTimeNanosecondsOffset);

    private readonly record struct DirectoryEntry(string Name, ulong Inode);

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        internal ulong Flags;
        internal ulong Mode;
        internal ulong Resolve;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacAttributeList
    {
        internal ushort BitmapCount;
        internal ushort Reserved;
        internal uint CommonAttributes;
        internal uint VolumeAttributes;
        internal uint DirectoryAttributes;
        internal uint FileAttributes;
        internal uint ForkAttributes;
    }

    private sealed class DirectoryFrame : IDisposable
    {
        private IntPtr _directoryStream;
        private readonly bool _ownsParent;
        private readonly bool _ownsDirectory;
        private bool _finished;

        internal DirectoryFrame(
            SafeUnixHandle directory,
            SafeUnixHandle parent,
            string name,
            string displayPath,
            int depth,
            bool ownsParent,
            bool ownsDirectory = true)
        {
            Directory = directory;
            Parent = parent;
            Name = name;
            DisplayPath = displayPath;
            Depth = depth;
            _ownsParent = ownsParent;
            _ownsDirectory = ownsDirectory;
        }

        internal SafeUnixHandle Directory { get; }
        internal SafeUnixHandle Parent { get; }
        internal string Name { get; }
        internal string DisplayPath { get; }
        internal int Depth { get; }
        internal bool CanDelete { get; private set; } = true;

        internal void PreventDelete() => CanDelete = false;

        internal bool TryReadNext(out DirectoryEntry? entry, out string? error)
        {
            entry = null;
            error = null;
            if (_finished) return false;
            if (_directoryStream == IntPtr.Zero)
            {
                // dup shares a directory's file offset. Repeated policy/walk
                // inspections of one held directory need independent cursors.
                // Opening '.' relative to that authority cannot retarget it.
                SafeUnixHandle cursor;
                try { cursor = OpenDirectoryAt(Directory, ".", refuseNestedMount: false); }
                catch (IOException ex) { error = ex.Message; _finished = true; return false; }
                using (cursor)
                {
                    _directoryStream = UnixNative.fdopendir(cursor.FileDescriptor);
                    if (_directoryStream == IntPtr.Zero)
                    {
                        error = LastError("open directory stream failed");
                        _finished = true;
                        return false;
                    }
                    cursor.SetHandleAsInvalid(); // closedir now owns the descriptor.
                }
            }

            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                var nativeEntry = ReadDirectoryWithRetry(_directoryStream);
                if (nativeEntry == IntPtr.Zero)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno != 0) error = new Win32Exception(errno).Message;
                    _finished = true;
                    return false;
                }

                string? name;
                ulong inode;
                if (OperatingSystem.IsMacOS())
                {
                    inode = unchecked((ulong)Marshal.ReadInt64(nativeEntry, 0));
                    var nameLength = unchecked((ushort)Marshal.ReadInt16(nativeEntry, 18));
                    name = Marshal.PtrToStringUTF8(IntPtr.Add(nativeEntry, 21), nameLength);
                }
                else
                {
                    inode = unchecked((ulong)Marshal.ReadInt64(nativeEntry, 0));
                    name = Marshal.PtrToStringUTF8(IntPtr.Add(nativeEntry, 19));
                }
                if (string.IsNullOrEmpty(name) || name is "." or "..") continue;
                entry = new DirectoryEntry(name, inode);
                return true;
            }
        }

        public void Dispose()
        {
            if (_directoryStream != IntPtr.Zero)
            {
                UnixNative.closedir(_directoryStream);
                _directoryStream = IntPtr.Zero;
            }
            if (_ownsDirectory) Directory.Dispose();
            if (_ownsParent) Parent.Dispose();
        }
    }

    private sealed class SafeUnixHandle : SafeHandleMinusOneIsInvalid
    {
        internal SafeUnixHandle(int fd, bool ownsHandle = true) : base(ownsHandle) =>
            SetHandle(new IntPtr(fd));

        internal int FileDescriptor => handle.ToInt32();

        protected override bool ReleaseHandle() => UnixNative.close(handle.ToInt32()) == 0;
    }

    private sealed class StatBuffer : IDisposable
    {
        internal StatBuffer() => Pointer = Marshal.AllocHGlobal(StatBufferSize);

        internal IntPtr Pointer { get; private set; }

        public void Dispose()
        {
            if (Pointer == IntPtr.Zero) return;
            Marshal.FreeHGlobal(Pointer);
            Pointer = IntPtr.Zero;
        }
    }

    private static class UnixConstants
    {
        internal static int DirectoryOpenFlags => OperatingSystem.IsMacOS()
            ? 0x00100000 | 0x00000100 | 0x01000000
            : LinuxOpenFlags.Directory | LinuxOpenFlags.NoFollow | LinuxOpenFlags.CloseOnExec;

        internal static int DirectoryFollowOpenFlags => OperatingSystem.IsMacOS()
            ? 0x00100000 | 0x01000000
            : LinuxOpenFlags.Directory | LinuxOpenFlags.CloseOnExec;

        internal static int NoFollowFlag => OperatingSystem.IsMacOS() ? 0x0020 : 0x0100;
        internal static int RemoveDirectoryFlag => OperatingSystem.IsMacOS() ? 0x0080 : 0x0200;
        internal const int Interrupted = 4;
        internal const ushort AttributeBitmapCount = 5;
        internal const uint AttributeCommonFullPath = 0x08000000;
        internal const int CurrentWorkingDirectory = -100;
        internal const long OpenAt2SystemCall = 437;
        internal const ulong ResolveNoCrossDevice = 0x01;
        internal const ulong ResolveNoSymlinks = 0x04;
        internal const ulong ResolveBeneath = 0x08;
    }

    private readonly record struct PlatformSupport(
        bool IsSupported,
        string? Error,
        int? NativeError);

    private static class UnixNative
    {
        [DllImport("libc", SetLastError = true)]
        internal static extern nint readlinkat(int directory, string name, [Out] byte[] buffer, nuint size);

        [DllImport("libc", SetLastError = true)]
        internal static extern int open(string path, int flags);

        [DllImport("libc", SetLastError = true)]
        internal static extern int openat(int directory, string path, int flags);

        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        internal static extern long syscall(
            long number,
            int directory,
            string path,
            ref OpenHow how,
            nuint size);

        [DllImport("libc", SetLastError = true)]
        internal static extern int fstat(int descriptor, IntPtr buffer);

        [DllImport("libc", SetLastError = true)]
        internal static extern int fgetattrlist(
            int descriptor,
            ref MacAttributeList attributes,
            [Out] byte[] buffer,
            nuint bufferSize,
            uint options);

        [DllImport("libc", SetLastError = true)]
        internal static extern nint readlink(string path, IntPtr buffer, nuint bufferSize);

        [DllImport("libc", SetLastError = true)]
        internal static extern int fstatat(int directory, string path, IntPtr buffer, int flags);

        [DllImport("libc", SetLastError = true)]
        internal static extern int unlinkat(int directory, string path, int flags);

        // F_DUPFD_CLOEXEC sets close-on-exec atomically with duplication. Plain
        // dup followed by F_SETFD would leave an inheritance race with exec.
        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        internal static extern int fcntl_linux(int descriptor, int command, int value);

        // Darwin ARM64 puts variadic arguments on the stack. Fill the remaining
        // six integer argument registers so fcntl's value is on the stack.
        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        internal static extern int fcntl_with_value_macos(int descriptor, int command,
            nint padding2, nint padding3, nint padding4, nint padding5,
            nint padding6, nint padding7, nint value);

        [DllImport("libc", SetLastError = true)]
        internal static extern int close(int descriptor);

        [DllImport("libc", SetLastError = true)]
        internal static extern IntPtr fdopendir(int descriptor);

        [DllImport("libc", SetLastError = true)]
        internal static extern IntPtr readdir(IntPtr directory);

        [DllImport("libc", SetLastError = true)]
        internal static extern int closedir(IntPtr directory);

        [DllImport("libc", SetLastError = true)]
        internal static extern IntPtr realpath(string path, IntPtr resolvedPath);

        [DllImport("libc")]
        internal static extern void free(IntPtr pointer);
    }
}
