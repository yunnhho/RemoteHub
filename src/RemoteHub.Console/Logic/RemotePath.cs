namespace RemoteHub.Console.Logic;

/// <summary>Windows-style path helpers for paths on the agent (the console may run elsewhere, so no System.IO.Path).</summary>
public static class RemotePath
{
    public static string Combine(string dir, string name) =>
        string.IsNullOrEmpty(dir) ? name : dir.EndsWith('\\') ? dir + name : dir + "\\" + name;

    public static string FileName(string path)
    {
        var t = path.TrimEnd('\\');
        var i = t.LastIndexOf('\\');
        return i < 0 ? t : t[(i + 1)..];
    }

    /// <summary>Parent directory; "" (drive list) when at a drive root.</summary>
    public static string Parent(string path)
    {
        var t = path.TrimEnd('\\');
        var i = t.LastIndexOf('\\');
        if (i < 0) return "";
        return i == 2 && t[1] == ':' ? t[..3] : t[..i];
    }

    /// <summary>Path of <paramref name="full"/> relative to <paramref name="root"/>, or null when outside.</summary>
    public static string? Relative(string root, string full)
    {
        var r = root.TrimEnd('\\') + "\\";
        return full.StartsWith(r, StringComparison.OrdinalIgnoreCase) ? full[r.Length..] : null;
    }
}
