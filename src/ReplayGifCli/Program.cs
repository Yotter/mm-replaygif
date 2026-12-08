using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ReplayGifCli;

internal static class Program
{
    private const string DefaultGameDir = @"C:\Program Files (x86)\Steam\steamapps\common\Mini Motorways";
    private const string DefaultFixtureFileName = "losangeles_human_run.mmreplay";
    private const string JobEnvVar = "REPLAYGIF_JOB_FILE";

    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 0;
        }

        string firstArg = args[0].Trim().ToLowerInvariant();
        if (firstArg is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        if (firstArg == "help")
        {
            if (args.Length >= 2)
            {
                return PrintCommandHelpOrUnknown(args[1].Trim().ToLowerInvariant());
            }

            PrintUsage();
            return 0;
        }

        string command = firstArg;

        // If --help or -h appears anywhere in the arguments, immediately print command help
        // and exit without building, checking for a running game, or executing anything.
        if (args.Skip(1).Any(IsHelpFlag))
        {
            return PrintCommandHelpOrUnknown(command);
        }

        var (options, unexpectedArgs) = ParseArgs(args.Skip(1).ToArray());
        if (unexpectedArgs.Count > 0)
        {
            WriteError($"Unexpected argument(s): {string.Join(" ", unexpectedArgs)}");
            WriteError("If a file path contains spaces (such as 'Mini Motorways'), wrap the full path in quotes:");
            WriteError("  --fixture \"C:\\Users\\...\\Mini Motorways\\ReplayFixtures\\your_run.mmreplay\"");
            return 2;
        }

        string repoRoot = FindRepoRoot();
        string gameDir = GetOpt(options, "game-dir", Environment.GetEnvironmentVariable("MINI_MOTORWAYS_DIR") ?? DefaultGameDir);
        string gameExe = Path.Combine(gameDir, "Mini Motorways.exe");
        string logFile = Path.Combine(gameDir, "BepInEx", "LogOutput.log");
        bool noBuild = HasFlag(options, "no-build");

        if (!File.Exists(gameExe))
        {
            WriteError($"Mini Motorways executable not found at: {gameExe}");
            WriteError("Pass --game-dir \"<path>\" or set MINI_MOTORWAYS_DIR.");
            return 2;
        }

        // Ensure Mini Motorways is not already running (would lock ReplayGif.dll and conflict with harness).
        if (Process.GetProcessesByName("Mini Motorways").Length > 0)
        {
            WriteError("Mini Motorways is currently running. Close it first so the CLI can build/deploy and launch cleanly.");
            return 2;
        }

        if (!noBuild)
        {
            if (!BuildAndDeployMod(repoRoot, gameDir))
            {
                return 2;
            }
        }

        string fixturesDir = Path.Combine(repoRoot, "tests", "fixtures");
        string outputDir = Path.Combine(repoRoot, "tests", "output");
        string tempDir = Path.Combine(repoRoot, "tests", "tmp");
        Directory.CreateDirectory(fixturesDir);
        Directory.CreateDirectory(outputDir);
        Directory.CreateDirectory(tempDir);

        return command switch
        {
            "test" => RunSuiteCommand(gameDir, gameExe, logFile, fixturesDir, outputDir, tempDir, options),
            "render" => RunRenderCommand(gameDir, gameExe, logFile, fixturesDir, outputDir, tempDir, options),
            "play" => RunPlayCommand(gameDir, gameExe, logFile, fixturesDir, tempDir, options),
            "list-maps" => RunListMapsCommand(gameDir, gameExe, logFile, tempDir, options),
            _ => UnknownCommand(command)
        };
    }

    private static int UnknownCommand(string cmd)
    {
        WriteError($"Unknown command '{cmd}'.");
        PrintUsage();
        return 2;
    }

    private static string ResolveFixturePath(string fixturesDir, Dictionary<string, string> opts, out string? error)
    {
        error = null;
        string defaultFixture = Path.Combine(fixturesDir, DefaultFixtureFileName);
        string fixture = Path.GetFullPath(GetOpt(opts, "fixture", defaultFixture));
        if (!File.Exists(fixture))
        {
            error = $"Fixture file not found: {fixture}";
        }

        return fixture;
    }

    private static int RunSuiteCommand(
        string gameDir,
        string gameExe,
        string logFile,
        string fixturesDir,
        string outputDir,
        string tempDir,
        Dictionary<string, string> opts)
    {
        string fixture = ResolveFixturePath(fixturesDir, opts, out string? fixtureErr);
        if (fixtureErr != null)
        {
            WriteError(fixtureErr);
            return 2;
        }

        string filter = GetOpt(opts, "filter", "");
        bool keepGifs = HasFlag(opts, "keep-gifs");
        int maxDim = GetIntOpt(opts, "max-dim", 480);
        int timeoutSec = GetIntOpt(opts, "timeout", 360);
        string gifDir = keepGifs ? Path.Combine(outputDir, "suite_gifs") : Path.Combine(tempDir, $"gifs_{Guid.NewGuid():N}");

        var job = new Dictionary<string, string>
        {
            ["command"] = "suite",
            ["fixture"] = fixture,
            ["filter"] = filter,
            ["keep_gifs"] = keepGifs ? "true" : "false",
            ["max_dim"] = maxDim.ToString(),
            ["temp_dir"] = gifDir
        };

        Console.WriteLine();
        WriteHeader("ReplayGif Automated Test Suite");
        Console.WriteLine($"  Mode:     GPU batchmode (-batchmode, save & leaderboard isolation ACTIVE)");
        Console.WriteLine($"  Fixture:  {fixture}");
        Console.WriteLine($"  Filter:   {(string.IsNullOrEmpty(filter) ? "(all tests)" : filter)}");
        Console.WriteLine($"  KeepGIFs: {(keepGifs ? gifDir : "false (auto-delete after validation)")}");
        Console.WriteLine();

        var (exitOk, result, rawLog) = ExecuteGameJob(gameDir, gameExe, logFile, tempDir, job, headless: true, timeoutSec);
        if (result == null)
        {
            WriteError("Test harness did not produce a result file.");
            PrintLogErrors(rawLog);
            return 1;
        }

        int passed = 0;
        int failed = 0;
        foreach (TestCaseResult tc in result.Cases)
        {
            if (tc.Passed)
            {
                passed++;
                WriteColored("[PASS] ", ConsoleColor.Green);
            }
            else
            {
                failed++;
                WriteColored("[FAIL] ", ConsoleColor.Red);
            }

            Console.Write($"{tc.Name,-46} ");
            WriteColored($"{tc.DurationSeconds,5:F1}s  ", ConsoleColor.DarkGray);
            Console.WriteLine(tc.Details);
        }

        Console.WriteLine();
        List<string> logErrors = ExtractBepInExErrors(rawLog);
        if (logErrors.Count > 0)
        {
            WriteColored($"BepInEx log reported {logErrors.Count} error line(s):\n", ConsoleColor.Yellow);
            foreach (string e in logErrors.Take(12))
            {
                Console.WriteLine("  " + e);
            }
            Console.WriteLine();
        }

        bool allOk = exitOk && result.Status == "ok" && failed == 0 && logErrors.Count == 0;
        WriteColored(
            $"Summary: {passed}/{passed + failed} passed, {failed} failed, {logErrors.Count} log error(s) in {result.DurationSeconds:F1}s.\n",
            allOk ? ConsoleColor.Green : ConsoleColor.Red);

        if (!keepGifs && Directory.Exists(gifDir))
        {
            try { Directory.Delete(gifDir, recursive: true); } catch { }
        }

        return allOk ? 0 : 1;
    }

    private static int RunRenderCommand(
        string gameDir,
        string gameExe,
        string logFile,
        string fixturesDir,
        string outputDir,
        string tempDir,
        Dictionary<string, string> opts)
    {
        string fixture = ResolveFixturePath(fixturesDir, opts, out string? fixtureErr);
        if (fixtureErr != null)
        {
            WriteError(fixtureErr);
            return 2;
        }

        string pinsRaw = GetOpt(opts, "pins", GetOpt(opts, "pips", "on")).Trim().ToLowerInvariant();
        bool showPins = pinsRaw is not ("off" or "none" or "false" or "0");
        string maxDim = GetOpt(opts, "max-dim", "960");
        int timeoutSec = GetIntOpt(opts, "timeout", 240);

        string nameStem = Path.GetFileNameWithoutExtension(fixture);
        string pinsLabel = showPins ? "pins" : "nopins";
        string defaultOut = Path.Combine(outputDir, $"{nameStem}_{pinsLabel}.gif");
        string outPath = Path.GetFullPath(GetOpt(opts, "out", defaultOut));

        var job = new Dictionary<string, string>
        {
            ["command"] = "render",
            ["fixture"] = fixture,
            ["pins"] = showPins ? "true" : "false",
            ["max_dim"] = maxDim,
            ["out"] = outPath
        };

        WriteHeader("ReplayGif On-the-Spot GIF Render");
        Console.WriteLine($"  Fixture: {fixture}");
        Console.WriteLine($"  Options: pins={(showPins ? "on" : "off")}, maxDim={maxDim} (200x, 12fps, active game theme)");
        Console.WriteLine($"  Output:  {outPath}");
        Console.WriteLine();

        var (exitOk, result, rawLog) = ExecuteGameJob(gameDir, gameExe, logFile, tempDir, job, headless: true, timeoutSec);
        if (!exitOk || result == null || result.Status != "ok")
        {
            WriteError(result?.Summary ?? "Render failed without harness result.");
            PrintLogErrors(rawLog);
            return 1;
        }

        WriteColored($"[OK] {result.Summary}\n", ConsoleColor.Green);
        Console.WriteLine($"     Saved: {outPath}");
        return 0;
    }

    private static int RunPlayCommand(
        string gameDir,
        string gameExe,
        string logFile,
        string fixturesDir,
        string tempDir,
        Dictionary<string, string> opts)
    {
        string state = GetOpt(opts, "state", "gameover").ToLowerInvariant();
        int timeoutSec = GetIntOpt(opts, "timeout", 300);

        if (state is not ("before-gameover" or "before" or "gameover" or "editor"))
        {
            WriteError($"Invalid --state '{state}'. Use: before-gameover, gameover, or editor.");
            return 2;
        }

        string fixture = ResolveFixturePath(fixturesDir, opts, out string? fixtureErr);
        if (fixtureErr != null)
        {
            WriteError(fixtureErr);
            return 2;
        }

        var job = new Dictionary<string, string>
        {
            ["command"] = "play",
            ["state"] = state,
            ["fixture"] = fixture
        };

        WriteHeader("ReplayGif Interactive Endgame Launcher");
        Console.WriteLine($"  Target State: {state}");
        Console.WriteLine($"  Fixture:      {fixture}");
        Console.WriteLine($"  Safety:       Save, stat & Steam Cloud isolation ACTIVE");
        Console.WriteLine();

        string jobFile = Path.Combine(tempDir, $"job_play_{Guid.NewGuid():N}.txt");
        string resultFile = Path.Combine(tempDir, $"result_play_{Guid.NewGuid():N}.json");
        job["result_file"] = resultFile;
        WriteJobFile(jobFile, job);

        var psi = new ProcessStartInfo
        {
            FileName = gameExe,
            WorkingDirectory = gameDir,
            UseShellExecute = false
        };
        psi.Environment[JobEnvVar] = jobFile;

        Process? proc = Process.Start(psi);
        if (proc == null)
        {
            WriteError("Failed to start Mini Motorways.");
            return 1;
        }

        Console.WriteLine($"Launched Mini Motorways (PID {proc.Id}). Waiting for endgame state '{state}'...");
        var sw = Stopwatch.StartNew();
        HarnessResult? res = null;
        while (sw.Elapsed.TotalSeconds < timeoutSec)
        {
            if (File.Exists(resultFile))
            {
                Thread.Sleep(150);
                res = TryReadResult(resultFile);
                if (res != null) break;
            }

            if (proc.HasExited)
            {
                break;
            }

            Thread.Sleep(250);
        }

        TryDelete(jobFile);
        TryDelete(resultFile);

        if (res == null || res.Status != "ok")
        {
            WriteError(res?.Summary ?? "Game did not report ready within timeout.");
            return 1;
        }

        WriteColored($"[READY] {res.Summary}\n", ConsoleColor.Green);
        if (state is "before-gameover" or "before")
        {
            Console.WriteLine("        Game started PAUSED right before Game Over (press Space or click Play to resume).");
        }
        Console.WriteLine("        Game window is open for interactive testing (press F7 anytime to export a human run fixture).");
        return 0;
    }

    private static int RunListMapsCommand(
        string gameDir,
        string gameExe,
        string logFile,
        string tempDir,
        Dictionary<string, string> opts)
    {
        int timeoutSec = GetIntOpt(opts, "timeout", 90);
        var job = new Dictionary<string, string> { ["command"] = "list-maps" };
        var (exitOk, result, rawLog) = ExecuteGameJob(gameDir, gameExe, logFile, tempDir, job, headless: true, timeoutSec);
        if (!exitOk || result == null || result.Status != "ok")
        {
            WriteError(result?.Summary ?? "Failed to query MapLibrary.");
            PrintLogErrors(rawLog);
            return 1;
        }

        WriteHeader("Mini Motorways MapLibrary Capabilities");
        if (result.Extra.TryGetValue("maps", out string? mapsBlob))
        {
            foreach (string line in mapsBlob.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                Console.WriteLine("  " + line);
            }
        }

        Console.WriteLine();
        Console.WriteLine(result.Summary);
        return 0;
    }

    // =========================================================================
    // Process runner & helpers
    // =========================================================================

    private static bool BuildAndDeployMod(string repoRoot, string gameDir)
    {
        string csproj = Path.Combine(repoRoot, "src", "ReplayGif", "ReplayGif.csproj");
        Console.Write("Building & deploying ReplayGif.dll... ");
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"build \"{csproj}\" -c Release \"/p:GameDir={gameDir}\" --nologo -v minimal",
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        using Process? proc = Process.Start(psi);
        if (proc == null)
        {
            WriteError("Could not launch dotnet build.");
            return false;
        }

        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
        {
            WriteColored("FAILED\n", ConsoleColor.Red);
            Console.WriteLine(stdout);
            Console.WriteLine(stderr);
            return false;
        }

        WriteColored("OK\n", ConsoleColor.Green);
        return true;
    }

    private static (bool ExitOk, HarnessResult? Result, string RawLog) ExecuteGameJob(
        string gameDir,
        string gameExe,
        string logFile,
        string tempDir,
        Dictionary<string, string> job,
        bool headless,
        int timeoutSec)
    {
        string jobFile = Path.Combine(tempDir, $"job_{Guid.NewGuid():N}.txt");
        string resultFile = Path.Combine(tempDir, $"result_{Guid.NewGuid():N}.json");
        job["result_file"] = resultFile;
        WriteJobFile(jobFile, job);

        try
        {
            if (File.Exists(logFile))
            {
                try { File.Delete(logFile); } catch { }
            }

            // IMPORTANT: Use -batchmode WITHOUT -nographics so Unity initializes a real D3D11 GPU
            // context for Camera.Render() / RenderTexture / ReadPixels while staying completely headless!
            var psi = new ProcessStartInfo
            {
                FileName = gameExe,
                Arguments = headless ? "-batchmode" : "",
                WorkingDirectory = gameDir,
                RedirectStandardOutput = headless,
                RedirectStandardError = headless,
                UseShellExecute = false
            };
            psi.Environment[JobEnvVar] = jobFile;

            using Process? proc = Process.Start(psi);
            if (proc == null)
            {
                return (false, null, "");
            }

            if (headless)
            {
                proc.OutputDataReceived += (_, _) => { };
                proc.ErrorDataReceived += (_, _) => { };
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
            }

            bool exited = proc.WaitForExit(timeoutSec * 1000);
            if (!exited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
                catch { }
                WriteError($"Timed out after {timeoutSec}s waiting for Mini Motorways job '{job["command"]}'.");
            }

            string rawLog = ReadFileShared(logFile);
            HarnessResult? result = TryReadResult(resultFile);
            bool succeeded = exited && result != null && string.Equals(result.Status, "ok", StringComparison.OrdinalIgnoreCase);
            return (succeeded, result, rawLog);
        }
        finally
        {
            TryDelete(jobFile);
            TryDelete(resultFile);
        }
    }

    private static void WriteJobFile(string path, Dictionary<string, string> job)
    {
        var sb = new StringBuilder();
        foreach (var kv in job)
        {
            sb.Append(kv.Key).Append('=').AppendLine(kv.Value ?? "");
        }

        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }

    private static HarnessResult? TryReadResult(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<HarnessResult>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch (Exception ex)
        {
            WriteError($"Failed to parse harness result JSON '{path}': {ex.Message}");
            return null;
        }
    }

    private static List<string> ExtractBepInExErrors(string rawLog)
    {
        var errs = new List<string>();
        if (string.IsNullOrEmpty(rawLog)) return errs;

        foreach (string line in rawLog.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("[Error", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("[Fatal", StringComparison.OrdinalIgnoreCase))
            {
                errs.Add(trimmed);
            }
        }

        return errs;
    }

    private static void PrintLogErrors(string rawLog)
    {
        if (string.IsNullOrEmpty(rawLog)) return;
        Console.WriteLine("--- Recent BepInEx LogOutput.log ---");
        string[] lines = rawLog.Split('\n');
        foreach (string line in lines.Skip(Math.Max(0, lines.Length - 35)))
        {
            Console.WriteLine(line.TrimEnd());
        }
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ReplayGif.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        return Directory.GetCurrentDirectory();
    }

    private static (Dictionary<string, string> Options, List<string> UnexpectedArgs) ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unexpected = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith("--"))
            {
                unexpected.Add(arg);
                continue;
            }

            string body = arg.Substring(2);
            int eq = body.IndexOf('=');
            if (eq > 0)
            {
                map[body.Substring(0, eq)] = body.Substring(eq + 1);
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
            {
                map[body] = args[++i];
            }
            else
            {
                map[body] = "true";
            }
        }

        return (map, unexpected);
    }

    private static string GetOpt(Dictionary<string, string> opts, string key, string fallback) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrEmpty(v) ? v : fallback;

    private static int GetIntOpt(Dictionary<string, string> opts, string key, int fallback) =>
        int.TryParse(GetOpt(opts, key, ""), out int v) ? v : fallback;

    private static bool HasFlag(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);

    private static string ReadFileShared(string path)
    {
        if (!File.Exists(path)) return "";
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void WriteHeader(string text)
    {
        WriteColored($"=== {text} ===\n", ConsoleColor.Cyan);
    }

    private static void WriteError(string text)
    {
        WriteColored($"[ERROR] {text}\n", ConsoleColor.Red);
    }

    private static void WriteColored(string text, ConsoleColor color)
    {
        ConsoleColor prev = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.Write(text);
        Console.ForegroundColor = prev;
    }

    private static bool IsHelpFlag(string arg) =>
        arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("-h", StringComparison.OrdinalIgnoreCase);

    private static int PrintCommandHelpOrUnknown(string command)
    {
        switch (command)
        {
            case "test":
                PrintTestHelp();
                return 0;
            case "render":
                PrintRenderHelp();
                return 0;
            case "play":
                PrintPlayHelp();
                return 0;
            case "list-maps":
                PrintListMapsHelp();
                return 0;
            default:
                return UnknownCommand(command);
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine(@"
ReplayGif CLI - Automated Testing, On-the-Spot GIF Rendering & Endgame Iteration

Usage:
  .\replaygif.ps1 <command> [options]
  .\replaygif.ps1 <command> --help

Commands:
  test         Build mod & run full automated test suite (generates, verifies & deletes GIFs).
  render       Render a GIF on the spot from a recorded .mmreplay fixture.
  play         Launch Mini Motorways directly into a recorded run before/after Game Over.
  list-maps    Query Mini Motorways' MapLibrary and print all maps & features (trains/boats/tunnels).

Common Options:
  --no-build          Skip building/deploying ReplayGif.dll first
  --game-dir <path>   Override Mini Motorways install directory (or set MINI_MOTORWAYS_DIR)
  --timeout <sec>     Override process timeout in seconds
  --help, -h          Print help for the CLI or a specific command without running anything

Run '.\replaygif.ps1 <command> --help' for detailed options and examples for any command.

In-game DebugMode Hotkeys:
  F6                  Toggle 10x gameplay fast-forward (with banner)
  F7                  Save current recorded run as a reusable .mmreplay fixture
");
    }

    private static void PrintTestHelp()
    {
        Console.WriteLine(@"
Command: test
  Build & deploy ReplayGif.dll and run the automated end-to-end test suite in headless
  GPU batchmode (-batchmode) using a recorded .mmreplay fixture. Validates GIF binaries,
  rendered pixels, pulse suppression, and the Photo-Mode UI, then cleans up temporary
  GIFs automatically and checks BepInEx/LogOutput.log for errors.
  Save, stat, and Steam Cloud isolation are always active.

Usage:
  .\replaygif.ps1 test [options]

Options:
  --fixture <path>    Path to a .mmreplay fixture (default: tests/fixtures/losangeles_human_run.mmreplay)
  --filter <text>     Run only test cases whose name contains <text> (e.g. pins, pulse, ui)
  --keep-gifs         Keep generated GIFs in tests/output/suite_gifs/ instead of deleting them
  --max-dim <px>      Max capture dimension for suite GIFs (default: 480)
  --no-build          Skip building and deploying ReplayGif.dll before running
  --game-dir <path>   Override Mini Motorways install directory (or set MINI_MOTORWAYS_DIR)
  --timeout <sec>     Process timeout in seconds (default: 360)
  --help, -h          Print this help message and exit without running

Examples:
  .\replaygif.ps1 test
  .\replaygif.ps1 test --filter ui
  .\replaygif.ps1 test --fixture ""C:\Users\...\Mini Motorways\ReplayFixtures\my_run.mmreplay""
  .\replaygif.ps1 test --keep-gifs --max-dim 960
");
    }

    private static void PrintRenderHelp()
    {
        Console.WriteLine(@"
Command: render
  Render a timelapse GIF on the spot in headless GPU batchmode from a recorded .mmreplay
  fixture using the active ReplayEngine & GifReplayEncoder settings (200x, 12fps, active
  game theme).

Usage:
  .\replaygif.ps1 render [options]

Options:
  --fixture <path>    Path to a .mmreplay fixture (default: tests/fixtures/losangeles_human_run.mmreplay;
                      quote paths containing spaces)
  --pins <on|off>     Show or hide destination pins (default: on)
  --max-dim <px>      Max output width/height in pixels (default: 960)
  --out <path.gif>    Output GIF file path (default: tests/output/<name>_<pins|nopins>.gif)
  --no-build          Skip building and deploying ReplayGif.dll before running
  --game-dir <path>   Override Mini Motorways install directory (or set MINI_MOTORWAYS_DIR)
  --timeout <sec>     Process timeout in seconds (default: 240)
  --help, -h          Print this help message and exit without running

Examples:
  .\replaygif.ps1 render
  .\replaygif.ps1 render --pins off --out tests\output\la_clean.gif
  .\replaygif.ps1 render --fixture ""C:\Users\...\Mini Motorways\ReplayFixtures\my_run.mmreplay"" --pins on
");
    }

    private static void PrintPlayHelp()
    {
        Console.WriteLine(@"
Command: play
  Launch a visible Mini Motorways window (with save, stat, and Steam Cloud isolation active)
  and fast-forward a recorded .mmreplay run straight into an endgame state for interactive
  visual and GIF editor iteration.

Usage:
  .\replaygif.ps1 play [options]

Options:
  --state <before-gameover|gameover|editor>
                      Target screen/state (default: gameover).
                      'before-gameover' (alias 'before') starts PAUSED right before Game Over.
  --fixture <path>    Path to a .mmreplay fixture (default: tests/fixtures/losangeles_human_run.mmreplay;
                      quote paths containing spaces)
  --no-build          Skip building and deploying ReplayGif.dll before running
  --game-dir <path>   Override Mini Motorways install directory (or set MINI_MOTORWAYS_DIR)
  --timeout <sec>     Startup/fast-forward timeout in seconds (default: 300)
  --help, -h          Print this help message and exit without running

Examples:
  .\replaygif.ps1 play --state before-gameover
  .\replaygif.ps1 play --state editor
  .\replaygif.ps1 play --fixture ""C:\Users\...\Mini Motorways\ReplayFixtures\my_run.mmreplay"" --state gameover
");
    }

    private static void PrintListMapsHelp()
    {
        Console.WriteLine(@"
Command: list-maps
  Query Mini Motorways' MapLibrary in headless mode and print all available maps along
  with their feature capabilities (trains, boats/ferries, tunnels, etc.).

Usage:
  .\replaygif.ps1 list-maps [options]

Options:
  --no-build          Skip building and deploying ReplayGif.dll before running
  --game-dir <path>   Override Mini Motorways install directory (or set MINI_MOTORWAYS_DIR)
  --timeout <sec>     Process timeout in seconds (default: 90)
  --help, -h          Print this help message and exit without running

Examples:
  .\replaygif.ps1 list-maps
  .\replaygif.ps1 list-maps --no-build
");
    }

    private sealed class HarnessResult
    {
        public string Command { get; set; } = "";
        public string Status { get; set; } = "";
        public string Summary { get; set; } = "";
        public double DurationSeconds { get; set; }
        public Dictionary<string, string> Extra { get; set; } = new();
        public List<TestCaseResult> Cases { get; set; } = new();
    }

    private sealed class TestCaseResult
    {
        public string Name { get; set; } = "";
        public bool Passed { get; set; }
        public double DurationSeconds { get; set; }
        public string Details { get; set; } = "";
    }
}
