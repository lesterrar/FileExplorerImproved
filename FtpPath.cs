using System;

namespace FileExpImproved;

/// FTP locations are written as ftp://host/remote/path. Kept as plain text so they flow through the same
/// navigation, history and list code as local folders. Only the helpers below understand the format.
internal static class FtpPath
{
    const string Scheme = "ftp://";

    public static bool IsFtp(string path) =>
        path != null && path.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    /// Host part of an ftp:// path, e.g. "ftp.example.com".
    public static string Host(string path)
    {
        string rest = path.Substring(Scheme.Length);
        int slash = rest.IndexOf('/');
        return slash < 0 ? rest : rest.Substring(0, slash);
    }

    /// Remote folder part, always starting with '/', e.g. "/pub/docs".
    public static string Remote(string path)
    {
        string rest = path.Substring(Scheme.Length);
        int slash = rest.IndexOf('/');
        string remote = slash < 0 ? "/" : rest.Substring(slash);
        return remote.Length > 1 ? remote.TrimEnd('/') : "/";
    }

    public static string Root(string host) => Scheme + host + "/";

    public static string Normalize(string path) =>
        Root(Host(path)) + Remote(path).TrimStart('/');

    public static string Parent(string path)
    {
        string remote = Remote(path);
        if (remote == "/") return path;
        int slash = remote.LastIndexOf('/');
        string parent = slash <= 0 ? "/" : remote.Substring(0, slash);
        return Root(Host(path)) + parent.TrimStart('/');
    }

    public static string Join(string folder, string name) =>
        Root(Host(folder)) + (Remote(folder) == "/" ? "" : Remote(folder).TrimStart('/') + "/") + name;

    /// Remote path (starts with '/') of a child name inside an ftp:// folder.
    public static string RemoteChild(string folder, string name) =>
        (Remote(folder) == "/" ? "" : Remote(folder)) + "/" + name;
}
