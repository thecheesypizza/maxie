using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace Apfs.Windows.Ipc;

/// <summary>One HFS+ volume that the HFSBridge service looks after.</summary>
/// <param name="State">"opening", "read", "write" or "off".</param>
/// <param name="Enabled">Nobody has made this volume read-only.</param>
/// <param name="Note">Why it is off, or why it is only read; empty if all is well.</param>
public sealed record HfsBridgeVolume(int Disk, char? Letter, string State, bool Enabled, long Size, long Start, string Note)
{
    public bool IsMounted => State is "read" or "write" && Letter is not null;
}

/// <summary>What the HFSBridge service knows at one moment.</summary>
/// <param name="Disks">Drive number → served by HFSBridge. Drives it has not looked at yet are missing.</param>
/// <param name="Left">Plain HFS+ drives that HFSBridge leaves to this program, with the reason: they can only be read.</param>
/// <param name="Protected">All drives are kept read-only.</param>
/// <param name="Lost">Drives that were unplugged while open for writing: letter and the time in ms, which identifies the event.</param>
public sealed record HfsBridgeState(IReadOnlyDictionary<int, bool> Disks, IReadOnlyList<HfsBridgeVolume> Volumes, IReadOnlyList<(char Letter, string Id)> Lost,
    IReadOnlyDictionary<int, string> Left, bool? Protected = null)
{
    /// <summary>Reads the answer to "status". Unknown lines are skipped; a malformed known line is an error, never a guess.</summary>
    public static HfsBridgeState Parse(string text)
    {
        var disks = new Dictionary<int, bool>();
        var volumes = new List<HfsBridgeVolume>();
        var lost = new List<(char, string)>();
        var left = new Dictionary<int, string>();
        bool? guarded = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\t');
            switch (f[0])
            {
                case "disk" when f.Length == 4:
                    disks[Number(f[1])] = f[2] == "1";
                    if (f[3].Length > 0) left[Number(f[1])] = f[3];
                    break;
                case "protect" when f.Length == 2:
                    guarded = f[1] == "1";
                    break;
                case "lost" when f.Length == 3 && f[1].Length == 1:
                    lost.Add((f[1][0], f[2]));
                    break;
                case "volume" when f.Length == 8:
                    char? letter = f[2] is [>= 'A' and <= 'Z' and var c] ? c : null;
                    volumes.Add(new HfsBridgeVolume(Number(f[1]), letter, f[3], f[4] == "1", Long(f[5]), Long(f[6]), f[7]));
                    break;
                case "disk" or "protect" or "lost" or "volume":
                    throw new InvalidDataException($"HFSBridge: {line}");
            }
        }
        return new HfsBridgeState(disks, volumes, lost, left, guarded);

        static int Number(string s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : throw new InvalidDataException($"HFSBridge: {s}");
        static long Long(string s) => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : throw new InvalidDataException($"HFSBridge: {s}");
    }
}

/// <summary>HFSBridge refused a command; the message is its own (English) sentence.</summary>
public sealed class HfsBridgeException(string message) : Exception(message);

/// <summary>
/// Talks to the HFSBridge service, which reads and writes plain HFS+ drives: one line out, one answer back, then it hangs up.
/// </summary>
public static class HfsBridgeClient
{
    public const string ServiceName = "HFSBridge";
    private const string PipeName = "HFSBridge";
    private const int MaxAnswer = 65536;

    /// <exception cref="HfsBridgeException">The service refused.</exception>
    /// <exception cref="IOException">The service is not there, is not the real one, or gave no complete answer.</exception>
    public static async Task<string> AskAsync(string command, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            // Identification only: whoever owns the pipe cannot act in the name of this service
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(cts.Token);
            if (!PipeProtocol.IsPipeOfService(pipe.SafePipeHandle, ServiceName)) throw new IOException("The HFSBridge pipe does not belong to its service");
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), cts.Token);
            var answer = new MemoryStream();
            var buffer = new byte[4096];
            int n;
            while ((n = await pipe.ReadAsync(buffer, cts.Token)) > 0)
            {
                answer.Write(buffer, 0, n);
                if (answer.Length > MaxAnswer) throw new IOException("The HFSBridge answer is too long");
            }
            return Result(Encoding.UTF8.GetString(answer.ToArray()));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("HFSBridge did not answer in time");
        }
    }

    internal static string Result(string answer)
    {
        int end = answer.IndexOf('\n');
        string first = end < 0 ? "" : answer[..end];
        if (first == "ok") return answer[(end + 1)..];
        if (first.StartsWith("error\t", StringComparison.Ordinal)) throw new HfsBridgeException(first[6..]);
        throw new IOException("HFSBridge gave no answer");
    }
}
