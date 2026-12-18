// CarbonPluginUpdater - Standalone Windows CLI tool (NOT a Carbon/Oxide plugin).
// Do NOT place this file inside your server's carbon/plugins/ or oxide/plugins/ folder.
// Compile with Windows built-in .NET Framework 4.x csc.exe (C# 5 syntax, requires Microsoft.VisualBasic.dll).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;

class CarbonPluginUpdater
{
    private const string ConfigFileName = "plugin_sources.txt";
    private const int RequestTimeoutMs = 10000;
    private const int MaxParallelRequests = 3;
    private const int MaxRemoteBytes = 10 * 1024 * 1024;

    private static readonly object ConsoleLock = new object();
    private static bool isChecking;

    // Matches uncommented [Info("Title", "Author", "Version")] attributes, including optional extra args and leading "v"
    private static readonly Regex InfoRegex = new Regex(
        @"^[\t ]*\[Info\s*\(\s*""[^""]*""\s*,\s*""[^""]*""\s*,\s*""v?([0-9]+(?:\.[0-9]+){1,3})""",
        RegexOptions.Multiline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2)
    );

    private static readonly Regex ClassRegex = new Regex(
        @"\bclass\s+[A-Za-z_][A-Za-z0-9_]*",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(2)
    );

    class CheckResult
    {
        public string FileName;
        public string LocalPath;
        public Version LocalVersion;
        public Version RemoteVersion;
        public string LocalVersionRaw;
        public string RemoteVersionRaw;
        public byte[] RemoteBytes;
        public string Status; // UPDATE, LATEST, LOCAL_NEWER, SKIP, NOT_FOUND, ERROR
        public string Message;
        public long ElapsedMs;
    }

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Title = "Carbon Plugin Updater";

        // Use TLS 1.2 only on .NET Framework 4.x to avoid Windows 11 Schannel TLS 1.3 timeouts,
        // and disable Expect100Continue to prevent unnecessary handshake stalls.
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
        ServicePointManager.Expect100Continue = false;
        ServicePointManager.UseNagleAlgorithm = false;
        ServicePointManager.DefaultConnectionLimit = 16;

        bool autoConfirm = args.Any(a => a.Equals("--auto", StringComparison.OrdinalIgnoreCase));
        bool noPause = autoConfirm || args.Any(a => a.Equals("--no-pause", StringComparison.OrdinalIgnoreCase));

        string exeDir = AppDomain.CurrentDomain.BaseDirectory;
        string configPath = Path.Combine(exeDir, ConfigFileName);

        if (!File.Exists(configPath))
        {
            CreateDefaultConfig(configPath);
        }

        string configuredDir;
        Dictionary<string, string> customSources = LoadConfig(configPath, out configuredDir);

        string argDir = args
            .Where(a => !a.StartsWith("--", StringComparison.Ordinal))
            .Select(a => CleanPathInput(a))
            .FirstOrDefault(a => !string.IsNullOrEmpty(a) && Directory.Exists(a));

        string pluginDir = ResolvePluginDir(exeDir, configPath, configuredDir, argDir, autoConfirm);
        if (string.IsNullOrEmpty(pluginDir) || !Directory.Exists(pluginDir))
        {
            WriteColoredLine(ConsoleColor.Red, "[ERROR] Valid plugins directory not found.");
            WriteColoredLine(ConsoleColor.DarkGray, "Set DIR= in " + configPath + " or drag and drop your plugins folder onto the exe.");
            WaitExit(noPause);
            return 1;
        }

        string[] files = Directory.GetFiles(pluginDir, "*.cs", System.IO.SearchOption.TopDirectoryOnly)
            .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (files.Length == 0)
        {
            Console.WriteLine("No .cs plugins found in: " + pluginDir);
            WaitExit(noPause);
            return 0;
        }

        Console.WriteLine("========================================================");
        Console.WriteLine(" Target folder: " + pluginDir);
        Console.WriteLine(string.Format(" Plugins found: {0} (checking with up to {1} parallel threads...)", files.Length, MaxParallelRequests));
        Console.WriteLine("========================================================");
        Console.WriteLine();

        ConcurrentBag<CheckResult> results = new ConcurrentBag<CheckResult>();
        ConcurrentDictionary<string, DateTime> inFlight = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        int completed = 0;

        lock (ConsoleLock)
        {
            isChecking = true;
        }

        Timer heartbeat = new Timer(delegate(object state)
        {
            lock (ConsoleLock)
            {
                if (!isChecking) return;
                KeyValuePair<string, DateTime>[] snapshot = inFlight.ToArray();
                if (snapshot.Length == 0) return;

                DateTime now = DateTime.UtcNow;
                List<string> active = new List<string>();
                foreach (KeyValuePair<string, DateTime> kv in snapshot.OrderBy(p => p.Value))
                {
                    double secs = (now - kv.Value).TotalSeconds;
                    if (secs >= 2.5)
                    {
                        active.Add(string.Format("{0} ({1}s)", kv.Key, (int)Math.Round(secs)));
                    }
                }
                if (active.Count > 0)
                {
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine(string.Format("[WAIT] Still checking {0} file(s): {1}", active.Count, string.Join(", ", active.ToArray())));
                    Console.ResetColor();
                }
            }
        }, null, 3000, 3000);

        Stopwatch totalSw = Stopwatch.StartNew();

        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelRequests }, filePath =>
        {
            string fileName = Path.GetFileName(filePath);
            inFlight[fileName] = DateTime.UtcNow;
            CheckResult res;
            try
            {
                res = CheckSinglePlugin(filePath, customSources);
            }
            catch (Exception ex)
            {
                res = new CheckResult
                {
                    FileName = fileName,
                    LocalPath = filePath,
                    Status = "ERROR",
                    Message = "Unhandled error: " + ex.Message,
                    ElapsedMs = 0
                };
            }
            finally
            {
                DateTime removed;
                inFlight.TryRemove(fileName, out removed);
            }

            results.Add(res);
            int done = Interlocked.Increment(ref completed);
            PrintCheckResult(done, files.Length, res);
            try { Console.Title = string.Format("Carbon Plugin Updater ({0}/{1})", done, files.Length); } catch { }
        });

        lock (ConsoleLock)
        {
            isChecking = false;
        }
        heartbeat.Dispose();
        totalSw.Stop();

        List<CheckResult> ordered = results.OrderBy(r => r.FileName, StringComparer.OrdinalIgnoreCase).ToList();
        List<CheckResult> toUpdate = ordered.Where(r => r.Status == "UPDATE").ToList();

        int countLatest = ordered.Count(r => r.Status == "LATEST");
        int countLocalNewer = ordered.Count(r => r.Status == "LOCAL_NEWER");
        int countSkip = ordered.Count(r => r.Status == "SKIP");
        int countNotFound = ordered.Count(r => r.Status == "NOT_FOUND");
        int countError = ordered.Count(r => r.Status == "ERROR");

        Console.WriteLine();
        Console.WriteLine(string.Format("Summary ({0:0.0}s): {1} update(s) | {2} latest | {3} local newer | {4} skipped | {5} not found | {6} error(s)",
            totalSw.Elapsed.TotalSeconds, toUpdate.Count, countLatest, countLocalNewer, countSkip, countNotFound, countError));
        Console.WriteLine("========================================================");

        if (toUpdate.Count == 0)
        {
            WriteColoredLine(ConsoleColor.Green, "All checks complete. No plugin updates available.");
            WaitExit(noPause);
            return 0;
        }

        Console.WriteLine(string.Format("Found {0} plugin update(s).", toUpdate.Count));
        Console.WriteLine("Each new file is staged as a temp file first; the old .cs file is moved to the Windows Recycle Bin before replacing.");

        bool proceed = autoConfirm;
        if (!proceed)
        {
            Console.Write("Apply updates now? (Y to confirm, any other key to cancel): ");
            string input = Console.ReadLine();
            proceed = input != null && input.Trim().Equals("Y", StringComparison.OrdinalIgnoreCase);
        }

        if (!proceed)
        {
            Console.WriteLine("Update canceled. No files were modified.");
            WaitExit(noPause);
            return 0;
        }

        Console.WriteLine();
        int successCount = 0;
        int writeFailCount = 0;

        foreach (CheckResult item in toUpdate)
        {
            string tempPath = item.LocalPath + ".updater.tmp";
            bool movedToRecycle = false;

            try
            {
                // 1. Stage to a temp file and verify byte length before touching the live plugin
                File.WriteAllBytes(tempPath, item.RemoteBytes);
                FileInfo fi = new FileInfo(tempPath);
                if (!fi.Exists || fi.Length != item.RemoteBytes.Length)
                {
                    throw new IOException("Staged file size mismatch.");
                }

                // 2. Move the existing file to the Windows Recycle Bin
                FileSystem.DeleteFile(
                    item.LocalPath,
                    UIOption.OnlyErrorDialogs,
                    RecycleOption.SendToRecycleBin
                );
                movedToRecycle = true;

                // 3. Rename the staged file into place
                File.Move(tempPath, item.LocalPath);

                WriteColoredLine(ConsoleColor.Green, string.Format("[UPDATED] {0} ({1} -> {2}) - old file moved to Recycle Bin",
                    item.FileName, item.LocalVersionRaw, item.RemoteVersionRaw));
                successCount++;
            }
            catch (Exception ex)
            {
                if (!movedToRecycle)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    WriteColoredLine(ConsoleColor.Red, string.Format("[WRITE FAILED] {0} (original untouched): {1}", item.FileName, ex.Message));
                }
                else
                {
                    WriteColoredLine(ConsoleColor.Red, string.Format("[RECOVERY] {0} old file is in the Recycle Bin, but replace failed (new file kept at {1}): {2}",
                        item.FileName, tempPath, ex.Message));
                }
                writeFailCount++;
            }
        }

        Console.WriteLine();
        Console.WriteLine(string.Format("Done. Updated {0} / {1} plugin(s).", successCount, toUpdate.Count));
        WaitExit(noPause);
        return writeFailCount > 0 ? 1 : 0;
    }

    private static void PrintCheckResult(int done, int total, CheckResult r)
    {
        string prefix = string.Format("[{0,2}/{1}] ", done, total);
        ConsoleColor color;
        string body;

        switch (r.Status)
        {
            case "UPDATE":
                color = ConsoleColor.Green;
                body = string.Format("[UPDATE]    {0,-26} {1} -> {2} ({3}ms)", r.FileName, r.LocalVersionRaw, r.RemoteVersionRaw, r.ElapsedMs);
                break;
            case "LATEST":
                color = ConsoleColor.DarkGray;
                body = string.Format("[LATEST]    {0,-26} v{1} ({2}ms)", r.FileName, r.LocalVersionRaw, r.ElapsedMs);
                break;
            case "LOCAL_NEWER":
                color = ConsoleColor.Cyan;
                body = string.Format("[NEWER]     {0,-26} local v{1} / remote v{2} ({3}ms)", r.FileName, r.LocalVersionRaw, r.RemoteVersionRaw, r.ElapsedMs);
                break;
            case "SKIP":
                color = ConsoleColor.Yellow;
                body = string.Format("[SKIPPED]   {0,-26} {1}", r.FileName, r.Message);
                break;
            case "NOT_FOUND":
                color = ConsoleColor.DarkYellow;
                body = string.Format("[NOT FOUND] {0,-26} {1} ({2}ms)", r.FileName, r.Message, r.ElapsedMs);
                break;
            default:
                color = ConsoleColor.Red;
                body = string.Format("[ERROR]     {0,-26} {1} ({2}ms)", r.FileName, r.Message, r.ElapsedMs);
                break;
        }

        lock (ConsoleLock)
        {
            Console.ForegroundColor = color;
            Console.WriteLine(prefix + body);
            Console.ResetColor();
        }
    }

    private static string ResolvePluginDir(string exeDir, string configPath, string configuredDir, string argDir, bool autoConfirm)
    {
        if (!string.IsNullOrEmpty(argDir))
        {
            return argDir;
        }

        if (!string.IsNullOrEmpty(configuredDir))
        {
            if (Directory.Exists(configuredDir))
            {
                return configuredDir;
            }
            WriteColoredLine(ConsoleColor.Red, "[WARNING] Configured DIR path does not exist: " + configuredDir);
            return null;
        }

        // Auto-detect carbon\plugins or oxide\plugins next to the executable
        string[] candidates = new string[]
        {
            Path.Combine(exeDir, "carbon", "plugins"),
            Path.Combine(exeDir, "oxide", "plugins")
        };
        foreach (string candidate in candidates)
        {
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        if (autoConfirm || IsInputRedirectedSafe())
        {
            return null;
        }

        Console.WriteLine("Plugins directory is not configured yet.");
        Console.Write("Paste or drag your plugins folder path here and press Enter: ");
        string input = CleanPathInput(Console.ReadLine());
        if (string.IsNullOrEmpty(input) || !Directory.Exists(input))
        {
            return null;
        }

        Console.Write("Save this path to " + ConfigFileName + " for next time? (Y/N): ");
        string saveAns = Console.ReadLine();
        if (saveAns != null && saveAns.Trim().Equals("Y", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                SaveDirToConfig(configPath, input);
                WriteColoredLine(ConsoleColor.Green, "Saved path to " + configPath);
            }
            catch (Exception ex)
            {
                WriteColoredLine(ConsoleColor.Yellow, "Could not update config file (continuing this run): " + ex.Message);
            }
        }

        Console.WriteLine();
        return input;
    }

    private static CheckResult CheckSinglePlugin(string filePath, Dictionary<string, string> customSources)
    {
        Stopwatch sw = Stopwatch.StartNew();
        string fileName = Path.GetFileName(filePath);
        CheckResult res = new CheckResult
        {
            FileName = fileName,
            LocalPath = filePath
        };

        bool isCustomUrl = false;
        string url = "https://umod.org/plugins/" + Uri.EscapeDataString(fileName);
        string customVal;
        if (customSources.TryGetValue(fileName, out customVal))
        {
            if (customVal.Equals("SKIP", StringComparison.OrdinalIgnoreCase))
            {
                res.Status = "SKIP";
                res.Message = "Marked SKIP in config";
                res.ElapsedMs = sw.ElapsedMilliseconds;
                return res;
            }

            Uri parsedUri;
            if (!Uri.TryCreate(customVal, UriKind.Absolute, out parsedUri) ||
                (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                res.Status = "ERROR";
                res.Message = "Invalid custom URL (only http/https supported)";
                res.ElapsedMs = sw.ElapsedMilliseconds;
                return res;
            }

            url = parsedUri.AbsoluteUri;
            isCustomUrl = true;
        }

        byte[] localBytes;
        try
        {
            localBytes = File.ReadAllBytes(filePath);
        }
        catch (Exception ex)
        {
            res.Status = "ERROR";
            res.Message = "Failed to read local file: " + ex.Message;
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        string localText = DecodeText(localBytes);
        string localRaw;
        res.LocalVersion = ParseVersion(localText, out localRaw);
        res.LocalVersionRaw = localRaw;
        if (res.LocalVersion == null)
        {
            res.Status = "SKIP";
            res.Message = "Could not parse [Info] version in local file";
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        byte[] remoteBytes;
        string dlStatus;
        string dlError;
        if (!DownloadWithRetry(url, isCustomUrl, out remoteBytes, out dlStatus, out dlError))
        {
            res.Status = dlStatus;
            res.Message = dlError;
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        if (remoteBytes == null || remoteBytes.Length < 100)
        {
            res.Status = "ERROR";
            res.Message = "Remote response is empty or too short";
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        string remoteText = DecodeText(remoteBytes);
        string trimmed = remoteText.TrimStart();
        if (trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            res.Status = "ERROR";
            res.Message = "Remote returned HTML/JSON instead of a .cs file";
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        bool hasClass = false;
        try
        {
            hasClass = ClassRegex.IsMatch(remoteText);
        }
        catch (RegexMatchTimeoutException)
        {
            res.Status = "ERROR";
            res.Message = "Regex timeout while inspecting remote file";
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        if (!hasClass)
        {
            res.Status = "ERROR";
            res.Message = "Remote content does not contain a C# class declaration";
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        string remoteRaw;
        res.RemoteVersion = ParseVersion(remoteText, out remoteRaw);
        res.RemoteVersionRaw = remoteRaw;
        if (res.RemoteVersion == null)
        {
            res.Status = "ERROR";
            res.Message = "Could not parse [Info] version in remote file";
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        int cmp = res.RemoteVersion.CompareTo(res.LocalVersion);
        if (cmp > 0)
        {
            res.Status = "UPDATE";
            res.RemoteBytes = remoteBytes;
        }
        else if (cmp == 0)
        {
            res.Status = "LATEST";
        }
        else
        {
            res.Status = "LOCAL_NEWER";
        }

        res.ElapsedMs = sw.ElapsedMilliseconds;
        return res;
    }

    private static bool DownloadWithRetry(string url, bool isCustomUrl, out byte[] data, out string errStatus, out string errMessage)
    {
        data = null;
        errStatus = "ERROR";
        errMessage = "";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            HttpWebRequest req = null;
            try
            {
                req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Proxy = null; // Skip system proxy / WPAD auto-detection stalls
                req.KeepAlive = false;
                req.Timeout = RequestTimeoutMs;
                req.ReadWriteTimeout = RequestTimeoutMs;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                req.AllowAutoRedirect = true;
                req.MaximumAutomaticRedirections = 5;
                req.UserAgent = "CarbonPluginUpdater/2.1";
                req.Accept = "*/*";

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream stream = resp.GetResponseStream())
                {
                    data = ReadStreamWithLimit(stream, MaxRemoteBytes);
                }
                return true;
            }
            catch (WebException wex)
            {
                using (WebResponse rawResp = wex.Response)
                {
                    HttpWebResponse resp = rawResp as HttpWebResponse;
                    if (resp != null)
                    {
                        int code = (int)resp.StatusCode;
                        if (code == 404)
                        {
                            errStatus = "NOT_FOUND";
                            errMessage = isCustomUrl
                                ? "Custom URL returned 404 Not Found"
                                : "Not found on uMod";
                            return false;
                        }

                        if (code == 429 && attempt == 0)
                        {
                            int waitMs = ParseRetryAfterMs(resp.Headers["Retry-After"], 3000);
                            Thread.Sleep(waitMs);
                            continue;
                        }

                        if (code >= 500 && code < 600 && attempt == 0)
                        {
                            Thread.Sleep(1500);
                            continue;
                        }

                        errMessage = string.Format("HTTP {0}: {1}", code, resp.StatusDescription);
                        return false;
                    }
                }

                if (attempt == 0 && (wex.Status == WebExceptionStatus.Timeout || wex.Status == WebExceptionStatus.ConnectFailure))
                {
                    Thread.Sleep(1500);
                    continue;
                }

                errMessage = "Download error: " + wex.Message;
                return false;
            }
            catch (Exception ex)
            {
                errMessage = "Unexpected error: " + ex.Message;
                return false;
            }
            finally
            {
                if (req != null)
                {
                    try { req.Abort(); } catch { }
                }
            }
        }

        errMessage = "Download failed after retry";
        return false;
    }

    private static byte[] ReadStreamWithLimit(Stream stream, int maxBytes)
    {
        if (stream == null)
            return new byte[0];

        using (MemoryStream ms = new MemoryStream())
        {
            byte[] buffer = new byte[16384];
            int total = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new IOException("Remote file exceeded maximum allowed size.");
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
    }

    private static int ParseRetryAfterMs(string headerValue, int defaultMs)
    {
        if (string.IsNullOrEmpty(headerValue))
            return defaultMs;

        int seconds;
        if (int.TryParse(headerValue.Trim(), out seconds))
        {
            return Math.Min(Math.Max(seconds, 1), 10) * 1000;
        }
        return defaultMs;
    }

    private static string DecodeText(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return string.Empty;

        // Strip BOM in memory so HTML checks and first-line regex matching work reliably
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        return Encoding.UTF8.GetString(bytes);
    }

    private static Version ParseVersion(string content, out string rawVersion)
    {
        rawVersion = null;
        Match m;
        try
        {
            m = InfoRegex.Match(content);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        if (!m.Success) return null;

        rawVersion = m.Groups[1].Value;
        Version v;
        if (!Version.TryParse(rawVersion, out v)) return null;

        // Pad to 4 parts so 1.2 and 1.2.0 compare as equal
        return new Version(
            v.Major,
            v.Minor,
            v.Build < 0 ? 0 : v.Build,
            v.Revision < 0 ? 0 : v.Revision
        );
    }

    private static void CreateDefaultConfig(string path)
    {
        string[] lines = new string[]
        {
            "# CarbonPluginUpdater Configuration",
            "# Path to your plugins folder (leave empty to auto-detect or prompt on launch; you can also drag a folder onto the exe)",
            "# Example: DIR=C:\\RustServer\\carbon\\plugins",
            "DIR=",
            "",
            "# Source override format: PluginName.cs=SKIP  or  PluginName.cs=https://direct-raw-url",
            "# Unlisted .cs files are checked against https://umod.org/plugins/PluginName.cs by default.",
            "",
            "# Paid, login-gated, or locally modified plugins (prevents overwriting custom edits)",
            "# ExamplePaidPlugin.cs=SKIP",
            "",
            "# Direct raw URL example (e.g. GitHub)",
            "# ExampleOpenSource.cs=https://raw.githubusercontent.com/user/repo/main/ExampleOpenSource.cs"
        };
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
    }

    private static Dictionary<string, string> LoadConfig(string path, out string pluginDir)
    {
        pluginDir = null;
        Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (string.IsNullOrEmpty(line) || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal))
                continue;

            int idx = line.IndexOf('=');
            if (idx <= 0) continue;

            string key = line.Substring(0, idx).Trim();
            string val = line.Substring(idx + 1).Trim();

            if (key.Equals("DIR", StringComparison.OrdinalIgnoreCase))
            {
                pluginDir = CleanPathInput(val);
            }
            else
            {
                map[key] = val;
            }
        }
        return map;
    }

    private static void SaveDirToConfig(string configPath, string newDir)
    {
        List<string> lines = File.Exists(configPath)
            ? new List<string>(File.ReadAllLines(configPath, Encoding.UTF8))
            : new List<string>();

        bool replaced = false;
        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim().TrimStart('\uFEFF');
            if (trimmed.StartsWith("DIR=", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = "DIR=" + newDir;
                replaced = true;
                break;
            }
        }

        if (!replaced)
        {
            lines.Insert(0, "DIR=" + newDir);
        }

        File.WriteAllLines(configPath, lines.ToArray(), new UTF8Encoding(false));
    }

    private static string CleanPathInput(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        return input.Trim().Trim('"').Trim();
    }

    private static bool IsInputRedirectedSafe()
    {
        try { return Console.IsInputRedirected; }
        catch { return false; }
    }

    private static void WriteColoredLine(ConsoleColor color, string message)
    {
        lock (ConsoleLock)
        {
            Console.ForegroundColor = color;
            Console.WriteLine(message);
            Console.ResetColor();
        }
    }

    private static void WaitExit(bool noPause)
    {
        if (noPause || IsInputRedirectedSafe())
            return;

        Console.WriteLine();
        Console.Write("Press any key to exit...");
        try { Console.ReadKey(true); } catch (InvalidOperationException) { }
    }
}
