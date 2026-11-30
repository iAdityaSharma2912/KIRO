using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

public sealed class NivoraPreferences
{
    public bool Completed { get; set; }
    public string DashboardName { get; set; } = "Nivora";
    public string AssistantName { get; set; } = "Nivora AI";
    public string HomeStyle { get; set; } = "scenery";
    public string Palette { get; set; } = "mint";
}

internal static class NivoraActions
{
    private static readonly Lock Sync = new();
    private static readonly Dictionary<int, Transfer> Transfers = [];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static long _lastAppRefresh;

    private sealed class Transfer
    {
        public List<byte> Bytes { get; } = [];
        public int Next { get; set; }
        public string? Result { get; set; }
        public long Touched { get; set; } = Environment.TickCount64;
    }

    public static bool IsShortcut(Shortcut shortcut) => shortcut.Cmd == shortcut.Id
        && shortcut.Id is "nivora-pc-action" or "nivora-refresh-apps" or "nivora-window-action";

    // The same paired endpoint, configured shortcut check and rate limit as standard phone controls.
    public static IResult? Run(Shortcut? shortcut, CheckedValue? number, PushStore push, int localPort)
    {
        if (shortcut is null || !IsShortcut(shortcut))
            return null;
        switch (shortcut.Id)
        {
            case "nivora-pc-action":
                if (number is null || !long.TryParse(number.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var packet))
                    return Results.BadRequest();
                Receive(packet, push);
                return Results.Ok();
            case "nivora-refresh-apps":
                if (!OperatingSystem.IsWindows()) return Results.Ok();
                var now = Environment.TickCount64;
                lock (Sync)
                {
                    if (now - _lastAppRefresh < 2500) return Results.Ok();
                    _lastAppRefresh = now;
                }
                return RunAppList("-Publish", localPort);
            case "nivora-window-action":
                if (number is null || !long.TryParse(number.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var ticket)
                    || ticket is < 1 or > 549755813888) return Results.BadRequest();
                return RunAppList(ticket.ToString(CultureInfo.InvariantCulture), localPort);
            default:
                return null;
        }
    }

    private static IResult RunAppList(string argument, int localPort)
    {
        if (!OperatingSystem.IsWindows()) return Results.BadRequest();
        try
        {
            using var resource = AppPaths.Resource("nivora-windows.ps1")!;
            using var reader = new StreamReader(resource);
            var script = "& {\n" + reader.ReadToEnd() + "\n} " + argument;
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var start = new ProcessStartInfo(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }
            };
            start.Environment["NIVORA_LOCAL_PORT"] = localPort.ToString(CultureInfo.InvariantCulture);
            using var process = Process.Start(start);
            return Results.Ok();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Results.Problem("Windows app controls are unavailable.");
        }
    }

    private static void Receive(long packet, PushStore push)
    {
        var id = (int)(packet >> 30);
        if (id is < 1 or > 511) return;
        var index = (int)((packet >> 24) & 63);
        byte[] block = [(byte)(packet >> 16), (byte)(packet >> 8), (byte)packet];
        object reply;
        lock (Sync)
        {
            var now = Environment.TickCount64;
            foreach (var stale in Transfers.Where(pair => now - pair.Value.Touched > 180000).Select(pair => pair.Key).ToArray())
                Transfers.Remove(stale);
            reply = ReceiveBlock(id, index, block, now);
        }
        push.Set($"kiro-action-{id}", JsonSerializer.SerializeToElement(reply), 25);
    }

    private static object ReceiveBlock(int id, int index, byte[] block, long now)
    {
        if (!Transfers.TryGetValue(id, out var transfer))
        {
            if (index != 0 || block[0] is < 1 or > 4 || block[1] is < 1 or > 144 || block[2] != 0)
                return new { message = "The request did not start correctly. Try again." };
            Transfers[id] = transfer = new();
        }
        if (transfer.Result is { } prior) return new { message = prior };
        if (index < transfer.Next && !transfer.Bytes.Skip(index * 3).Take(3).SequenceEqual(block))
            return new { message = "Another request used this identifier. Try again." };
        if (index != transfer.Next) return new { next = transfer.Next };
        transfer.Bytes.AddRange(block);
        transfer.Next++;
        transfer.Touched = now;
        var count = transfer.Bytes[1];
        if (transfer.Bytes.Count < 6 + count) return new { next = transfer.Next };

        var bytes = transfer.Bytes.Skip(6).Take(count).ToArray();
        var checksum = transfer.Bytes[3] << 16 | transfer.Bytes[4] << 8 | transfer.Bytes[5];
        transfer.Result = Checksum(bytes) == checksum ? Execute(transfer.Bytes[0], bytes) : "The request arrived incomplete. Try again.";
        transfer.Bytes.Clear();
        return new { message = transfer.Result };
    }

    private static uint Checksum(byte[] bytes)
    {
        var value = 0x811c9dc5u;
        foreach (var b in bytes) value = unchecked((value ^ b) * 0x01000193u);
        return value & 0xffffff;
    }

    private static string Execute(int action, byte[] bytes)
    {
        try
        {
            var text = StrictUtf8.GetString(bytes);
            if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl))
                return "Enter a valid search or filename.";
            if (action == 2) return CreateFile(text);
            if (action == 4)
                return KeySender.TryTypeText(text, CancellationToken.None)
                    ? "Typed into the focused PC window."
                    : "The PC did not accept the text. Focus a text field and try again.";

            var url = (action == 3 ? "https://www.youtube.com/results?search_query=" : "https://www.bing.com/search?q=") + Uri.EscapeDataString(text);
            if (OperatingSystem.IsWindows())
            {
                var edge = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData }
                    .Select(root => Environment.GetFolderPath(root))
                    .Where(root => root.Length > 0)
                    .Select(root => Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"))
                    .FirstOrDefault(File.Exists);
                if (edge is null) return "Microsoft Edge is not installed in a supported location.";
                using var process = Process.Start(new ProcessStartInfo(edge) { UseShellExecute = false, ArgumentList = { url } });
            }
            else
            {
                using var process = Process.Start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xdg-open")
                    { UseShellExecute = false, ArgumentList = { url } });
            }
            return action == 3 ? "Opened YouTube results. Choose a video to play." : "Opened the search on the computer.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "The computer could not complete the action.";
        }
    }

    private static string CreateFile(string name)
    {
        if (name.Length > 90 || name != name.Trim() || name.IndexOfAny("<>:\"/\\|?*".ToCharArray()) >= 0
            || Regex.IsMatch(name.Split('.')[0].TrimEnd(), @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            || Path.GetExtension(name).ToLowerInvariant() is not (".txt" or ".md" or ".csv"))
            return "Choose one valid .txt, .md or .csv filename.";
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(documents)) return "The computer’s Documents folder is unavailable.";
        var folder = Path.Combine(documents, "Nivora Files");
        Directory.CreateDirectory(folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            return "Nivora Files points to another location. No file was created.";
        var path = Path.Combine(folder, name);
        try { using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write); }
        catch (IOException) when (File.Exists(path) || Directory.Exists(path))
        {
            return $"“{name}” already exists in Nivora Files.";
        }
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
            }
            catch (System.ComponentModel.Win32Exception) { return $"Created “{name}” in Documents → Nivora Files."; }
        }
        return $"Created “{name}” in Documents → Nivora Files.";
    }
}
