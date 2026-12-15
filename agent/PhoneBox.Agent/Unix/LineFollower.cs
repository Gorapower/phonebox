using System.Diagnostics;

namespace PhoneBox.Agent;

/// <summary>A running watcher that reports changes; <see cref="Running"/> turns false once it has ended.</summary>
internal interface IChangeWatch : IDisposable
{
    bool Running { get; }
}

/// <summary>
/// One long-running tool whose output lines report changes (<c>pw-dump --monitor</c>, <c>pactl subscribe</c>,
/// <c>playerctl --follow</c>), read line by line: one process for as long as a panel looks, instead of one start per
/// reading. Started with an argument list, never through a shell; killed on <see cref="Dispose"/>.
/// </summary>
internal sealed class LineFollower : IChangeWatch
{
    private readonly Process _process;
    private volatile bool _ended;

    private LineFollower(Process process, Action<string> onLine)
    {
        _process = process;
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                    try { onLine(line); } catch { }
            }
            catch { }
            finally { _ended = true; }
        });
    }

    public bool Running => !_ended;

    /// <summary>Starts the tool, or null when it could not be started.</summary>
    public static LineFollower? Start(string path, IReadOnlyList<string> args, Action<string> onLine)
    {
        Process? process = null;
        try
        {
            var psi = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = AppPaths.NeutralCwd,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            process = Process.Start(psi);
            return process is null ? null : new LineFollower(process, onLine);
        }
        catch
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
            process?.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        _ended = true;
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
        // the pipes stay open until a GC otherwise (as in ToolProcess)
        try { _process.StandardOutput.Close(); } catch { }
        try { _process.StandardError.Close(); } catch { }
        _process.Dispose();
    }
}
