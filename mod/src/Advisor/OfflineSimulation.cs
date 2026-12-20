using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace SpireAdvisor.Advisor;

/// <summary>Runs an isolated local worker without making any game or Godot calls.</summary>
internal static class OfflineSimulation
{
    public static string? LastCombatSave(string current)
    {
        JsonObject live = JsonNode.Parse(current)!.AsObject();
        string steam = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SlayTheSpire2", "steam");
        if (!Directory.Exists(steam)) return null;
        string? selected = null;
        DateTime latest = DateTime.MinValue;
        foreach (string account in Directory.EnumerateDirectories(steam))
        {
            string modded = Path.Combine(account, "modded");
            if (!Directory.Exists(modded)) continue;
            foreach (string profile in Directory.EnumerateDirectories(modded, "profile*"))
            {
                string path = Path.Combine(profile, "saves", "current_run.save");
                if (!File.Exists(path)) continue;
                try
                {
                    DateTime stamp = File.GetLastWriteTimeUtc(path);
                    if (stamp < latest) continue;
                    string text = File.ReadAllText(path);
                    JsonObject candidate = JsonNode.Parse(text)!.AsObject();
                    if (candidate["pre_finished_room"] is not JsonObject
                        || live["rng"]?["seed"] == null
                        || !JsonNode.DeepEquals(candidate["rng"]?["seed"], live["rng"]?["seed"])
                        || !JsonNode.DeepEquals(candidate["start_time"], live["start_time"])
                        || !JsonNode.DeepEquals(candidate["current_act_index"], live["current_act_index"])
                        || !JsonNode.DeepEquals(candidate["visited_map_coords"], live["visited_map_coords"]))
                        continue;
                    selected = text;
                    latest = stamp;
                }
                catch (IOException) { }
                catch (System.Text.Json.JsonException) { }
            }
        }
        return selected;
    }

    public static async Task<JsonObject> Preview(string snapshot, string character)
    {
        try { return await Start(snapshot, -1, character, preview: true); }
        finally
        {
            try { File.Delete(snapshot); } catch (IOException) { }
        }
    }

    internal sealed record Progress(int Act, int Floor, int Decisions);

    private static async Task<string> ReadDiagnostics(StreamReader reader, Action<Progress>? onProgress)
    {
        const string marker = "SPIRE_PROGRESS ";
        Queue<string> recent = new();
        while (await reader.ReadLineAsync() is string line)
        {
            if (line.StartsWith(marker, StringComparison.Ordinal))
            {
                try
                {
                    var row = JsonNode.Parse(line[marker.Length..]);
                    if (row?["act"]?.GetValue<int>() is int act
                        && row["floor"]?.GetValue<int>() is int floor
                        && row["decisions"]?.GetValue<int>() is int decisions)
                        onProgress?.Invoke(new Progress(act, floor, decisions));
                }
                catch (System.Text.Json.JsonException) { }
                catch (InvalidOperationException) { }
                catch (FormatException) { }
                continue;
            }
            if (recent.Count == 32) recent.Dequeue();
            recent.Enqueue(line);
        }
        return string.Join("\n", recent);
    }

    internal static string FailureDetail(Exception error)
    {
        string[] lines = error.Message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (string line in lines)
            if (line.StartsWith("restore alignment refused:", StringComparison.Ordinal))
                return line;
        return lines.Length > 0 ? lines[^1] : error.GetType().Name;
    }

    private static string SettingsPath => Path.Combine(Log.Dir, "offline-simulation.json");

    private static JsonObject LoadSettings() => JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();

    private static string Get(JsonObject cfg, string key) => cfg[key]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Missing offline setting: {key}");

    private static string ModelPath(JsonObject cfg, string character) =>
        Path.Combine(Log.Dir, "models", Get(cfg, "model_" + character.ToUpperInvariant()));

    public static bool HasModel(string character)
    {
        try { return File.Exists(ModelPath(LoadSettings(), character)); }
        catch (Exception) { return false; }
    }

    private static ProcessStartInfo Worker(JsonObject cfg)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Get(cfg, "python"),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in new[] { "-X", "utf8", "-u", Get(cfg, "script") })
            psi.ArgumentList.Add(arg);
        return psi;
    }

    private static void AddHost(ProcessStartInfo psi, JsonObject cfg)
    {
        foreach (string arg in new[] { "wsl.exe", "-d", "Ubuntu", "--exec", Get(cfg, "dotnet"), Get(cfg, "host") })
            psi.ArgumentList.Add(arg);
    }

    // Probe without a live observation, a game save, or a model run.
    public static Task<bool> Probe() => Task.Run(async () =>
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(SettingsPath)) return false;
        try
        {
            JsonObject cfg = LoadSettings();
            if (!File.Exists(Get(cfg, "script")) || !Directory.Exists(Get(cfg, "vocab")))
                throw new InvalidOperationException("Offline script or vocabulary directory is missing");
            var psi = Worker(cfg);
            psi.ArgumentList.Add("--probe-host");
            AddHost(psi, cfg);
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Offline worker did not start");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException("Offline host probe timed out");
            }
            if (process.ExitCode != 0 || (await stdout).Trim() != "offline-host-ready")
                throw new InvalidOperationException((await stderr).Trim());
            return true;
        }
        catch (Exception ex)
        {
            Log.Info("Offline simulation unavailable; using standard Advisor: " + FailureDetail(ex));
            return false;
        }
    });

    public static Task<JsonObject> Start(string snapshot, int action, string character,
        bool preview = false, Action<Progress>? onProgress = null)
    {
        return Task.Run(async () =>
        {
            JsonObject cfg = LoadSettings();
            var psi = Worker(cfg);
            psi.ArgumentList.Add(preview ? "--preview" : "--action");
            if (!preview) psi.ArgumentList.Add(action.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (string arg in new[] { "--model", ModelPath(cfg, character), "--vocab", Get(cfg, "vocab") })
                psi.ArgumentList.Add(arg);
            if (cfg["diagnostic_floor_and_tail"]?.GetValue<bool>() == true)
                psi.ArgumentList.Add("--diagnostic-floor-and-tail");
            psi.ArgumentList.Add(snapshot);
            AddHost(psi, cfg);

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Worker did not start");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = ReadDiagnostics(process.StandardError, onProgress);
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(7));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException("Offline simulation exceeded seven minutes");
            }
            string stdout = await output;
            string stderr = await errors;
            JsonObject? result = null;
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                try { result = JsonNode.Parse(stdout) as JsonObject; }
                catch (System.Text.Json.JsonException) { }
            }
            if (preview)
            {
                if (result?["preview"] is JsonObject predictions && predictions.Count > 0) return result;
                throw new InvalidOperationException((stdout + "\n" + stderr).Trim());
            }
            if (result?["branches"] is not JsonArray { Count: 1 })
                throw new InvalidOperationException((stdout + "\n" + stderr).Trim());
            string directory = Path.Combine(Log.Dir, "offline-results");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, Path.GetFileNameWithoutExtension(snapshot) + "-simulation.json");
            File.WriteAllText(path + ".tmp", stdout);
            File.Move(path + ".tmp", path);
            return result;
        });
    }
}
