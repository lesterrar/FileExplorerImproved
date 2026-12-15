using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using FluentFTP;

namespace FileExpImproved;

/// One signed-in FTP connection. FluentFTP clients are not thread-safe, so every call takes the lock.
internal sealed class FtpSession : IDisposable
{
    readonly FtpClient _client;
    readonly object _lock = new();
    public string Host { get; }

    FtpSession(string host, FtpClient client)
    {
        Host = host;
        _client = client;
    }

    /// Connects over explicit FTPS (AUTH TLS) when encrypted is true. Certificates are validated unless
    /// acceptAnyCertificate is set, which the user must choose for self-signed servers.
    public static FtpSession Connect(string host, string user, string password, bool encrypted = false, bool acceptAnyCertificate = false)
    {
        string u = string.IsNullOrEmpty(user) ? "anonymous" : user;
        // "host:port" is accepted; without a port the standard FTP port 21 is used.
        string server = host;
        int port = 21;
        int colon = host.LastIndexOf(':');
        if (colon > 0 && int.TryParse(host.Substring(colon + 1), out int parsed))
        {
            server = host.Substring(0, colon);
            port = parsed;
        }
        var client = new FtpClient(server, new NetworkCredential(u, password ?? ""), port);
        if (encrypted)
        {
            client.Config.EncryptionMode = FtpEncryptionMode.Explicit;
            client.Config.DataConnectionEncryption = true;
            client.Config.ValidateAnyCertificate = acceptAnyCertificate;
        }
        else
        {
            client.Config.EncryptionMode = FtpEncryptionMode.None;
        }
        client.Connect();
        return new FtpSession(host, client);
    }

    /// Lists one remote folder. Hidden entries (leading dot) are skipped unless showHidden is set.
    public List<FileItem> List(string ftpFolder, bool showHidden)
    {
        var result = new List<FileItem>();
        string remote = FtpPath.Remote(ftpFolder);
        lock (_lock)
        {
            foreach (var e in _client.GetListing(remote, FtpListOption.Auto))
            {
                if (e.Name is "." or ".." or null) continue;
                bool hidden = e.Name.StartsWith('.');
                if (hidden && !showHidden) continue;
                bool isDir = e.Type == FtpObjectType.Directory;
                var (icon, type) = IconCache.Get(e.Name, isDir);
                result.Add(new FileItem
                {
                    Name = e.Name,
                    FullPath = FtpPath.Join(ftpFolder, e.Name),
                    IsDir = isDir,
                    Size = isDir ? 0 : e.Size,
                    Modified = e.Modified,
                    Hidden = hidden,
                    Icon = icon,
                    TypeName = isDir ? "File folder" : type,
                });
            }
        }
        return result;
    }

    /// Downloads one remote file. An existing local file is never overwritten: the new one is renamed.
    public void Download(string ftpFilePath, string localFolder)
    {
        string name = Path.GetFileName(FtpPath.Remote(ftpFilePath));
        string local = Path.Combine(localFolder, name);
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        for (int n = 2; File.Exists(local); n++)
            local = Path.Combine(localFolder, $"{stem} ({n}){ext}");
        lock (_lock) _client.DownloadFile(local, FtpPath.Remote(ftpFilePath), FtpLocalExists.Overwrite);
    }

    /// Uploads one local file into an ftp:// folder. A name that already exists on the server gets a number, so
    /// nothing on the server is overwritten. Returns the remote name that was used.
    public string Upload(string localFile, string ftpFolder)
    {
        string name = Path.GetFileName(localFile);
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        lock (_lock)
        {
            string remoteName = name;
            for (int n = 2; _client.FileExists(FtpPath.RemoteChild(ftpFolder, remoteName)); n++)
                remoteName = $"{stem} ({n}){ext}";
            _client.UploadFile(localFile, FtpPath.RemoteChild(ftpFolder, remoteName), FtpRemoteExists.Skip);
            return remoteName;
        }
    }

    /// Uploads a local folder tree into an ftp:// folder. Existing server folders are reused; file name clashes are
    /// numbered, as in Upload. Reparse points (junctions, symlinks) are skipped so a loop cannot be followed.
    public void UploadFolder(string localDir, string ftpFolder)
    {
        string childUri = FtpPath.Join(ftpFolder, Path.GetFileName(localDir.TrimEnd('\\')));
        string remote = FtpPath.Remote(childUri);
        lock (_lock)
        {
            if (!_client.DirectoryExists(remote)) _client.CreateDirectory(remote);
        }
        foreach (var file in Directory.EnumerateFiles(localDir))
            Upload(file, childUri);
        foreach (var dir in Directory.EnumerateDirectories(localDir))
        {
            if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) continue;
            UploadFolder(dir, childUri);
        }
    }

    /// Deletes one file, or a folder with everything inside it. This is permanent: FTP has no Recycle Bin.
    public void DeleteItem(string ftpPath, bool isDir)
    {
        string remote = FtpPath.Remote(ftpPath);
        lock (_lock)
        {
            if (isDir) _client.DeleteDirectory(remote, FtpListOption.Recursive);
            else _client.DeleteFile(remote);
        }
    }

    /// Renames a file or folder on the server inside its own folder. Refuses to overwrite an existing name.
    public void Rename(string ftpPath, bool isDir, string newName)
    {
        if (newName.IndexOfAny(new[] { '/', '\\' }) >= 0) throw new IOException("A name can't contain / or \\.");
        string from = FtpPath.Remote(ftpPath);
        int slash = from.LastIndexOf('/');
        string parent = slash <= 0 ? "/" : from.Substring(0, slash);
        string to = (parent == "/" ? "" : parent) + "/" + newName;
        lock (_lock)
        {
            if (_client.FileExists(to) || _client.DirectoryExists(to))
                throw new IOException($"An item named \"{newName}\" already exists here.");
            if (isDir) _client.MoveDirectory(from, to);
            else _client.MoveFile(from, to);
        }
    }

    /// Creates "New folder" (numbered if taken) in an ftp:// folder. Returns the name used.
    public string NewFolder(string ftpFolder)
    {
        lock (_lock)
        {
            string name = "New folder";
            for (int n = 2; _client.DirectoryExists(FtpPath.RemoteChild(ftpFolder, name)) || _client.FileExists(FtpPath.RemoteChild(ftpFolder, name)); n++)
                name = $"New folder ({n})";
            _client.CreateDirectory(FtpPath.RemoteChild(ftpFolder, name));
            return name;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _client.Disconnect(); } catch (Exception) { }
            _client.Dispose();
        }
    }
}
