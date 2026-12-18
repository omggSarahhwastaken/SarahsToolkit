using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using SarahsToolkit.Models;

namespace SarahsToolkit.Services
{
    public class TweakService
    {
        private class CachedState
        {
            public TweakState State { get; set; }
            public string Error { get; set; }
            public DateTime At { get; set; }
        }

        private readonly Dictionary<string, CachedState> _stateCache =
            new Dictionary<string, CachedState>(StringComparer.OrdinalIgnoreCase);
        private readonly object _cacheLock = new object();
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

        public List<TweakDefinition> LoadTweaks()
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var json = EmbeddedData.Read("tweaks.json");
            return JsonSerializer.Deserialize<List<TweakDefinition>>(json, opts) ?? new List<TweakDefinition>();
        }

        public TweakState GetState(TweakDefinition tweak)
        {
            CachedState cached;
            lock (_cacheLock)
            {
                if (_stateCache.TryGetValue(tweak.Id, out cached) &&
                    DateTime.UtcNow - cached.At < CacheTtl)
                    return cached.State;
            }

            TweakState state;
            string error = "";
            try
            {
                if (!string.IsNullOrWhiteSpace(tweak.CheckScript))
                {
                    var r = RunCheckScript(tweak.CheckScript);
                    if (r.ExitCode == -1 || r.ExitCode == 99)
                    {
                        state = TweakState.Unknown;
                        error = r.Error;
                    }
                    else
                    {
                        state = r.ExitCode == 0 ? TweakState.Applied : TweakState.NotApplied;
                    }
                }
                else
                {
                    var c = tweak.Check;
                    if (c == null)
                    {
                        state = TweakState.Unknown;
                        error = "no check defined for this tweak";
                    }
                    else
                    {
                        string actual = ReadValue(c.Hive, c.KeyPath, c.ValueName, c.Kind);
                        if (actual == null) state = TweakState.NotApplied;
                        else state = string.Equals(actual, c.Expected, StringComparison.OrdinalIgnoreCase)
                            ? TweakState.Applied
                            : TweakState.NotApplied;
                    }
                }
            }
            catch (Exception ex)
            {
                state = TweakState.Unknown;
                error = ex.GetType().Name + ": " + ex.Message;
            }
            lock (_cacheLock)
                _stateCache[tweak.Id] = new CachedState { State = state, Error = error, At = DateTime.UtcNow };
            return state;
        }

        public string GetStateError(TweakDefinition tweak)
        {
            CachedState cached;
            lock (_cacheLock)
            {
                if (_stateCache.TryGetValue(tweak.Id, out cached) &&
                    DateTime.UtcNow - cached.At < CacheTtl)
                    return cached.Error ?? "";
            }
            GetState(tweak);
            lock (_cacheLock)
            {
                if (_stateCache.TryGetValue(tweak.Id, out cached))
                    return cached.Error ?? "";
            }
            return "";
        }

        public void Apply(TweakDefinition tweak)
        {
            RestorePointService.TryCreateOnce();
            InvalidateCache(tweak);
            if (PowerBackupService.IsPowerTweak(tweak.Id))
            {
                try { PowerBackupService.CaptureIfAbsent(tweak.Id); }
                catch { }
            }
            RunCheckedScript(tweak.ApplyScript);
            foreach (var op in tweak.Apply) WriteOperation(op);
        }

        public void Revert(TweakDefinition tweak)
        {
            RestorePointService.TryCreateOnce();
            InvalidateCache(tweak);
            bool restored = PowerBackupService.IsPowerTweak(tweak.Id) &&
                PowerBackupService.TryRestore(tweak.Id);
            if (!restored)
            {
                RunCheckedScript(tweak.RevertScript);
                if (PowerBackupService.IsPowerTweak(tweak.Id))
                    PowerBackupService.Clear(tweak.Id);
            }
            foreach (var op in tweak.Revert) WriteOperation(op);
        }

        private void InvalidateCache(TweakDefinition tweak)
        {
            lock (_cacheLock)
            {
                if (PowerBackupService.IsPowerTweak(tweak.Id))
                    _stateCache.Clear();
                else
                    _stateCache.Remove(tweak.Id);
            }
        }

        private static PowerShellResult RunScript(string script)
        {
            return PowerShellRunner.RunScript(script, 1);
        }

        private static PowerShellResult RunCheckScript(string script)
        {
            return PowerShellRunner.RunScript(script, CheckTimeout);
        }

        private static void RunCheckedScript(string script)
        {
            if (string.IsNullOrWhiteSpace(script)) return;
            var r = RunScript(script);
            if (r.ExitCode != 0)
                throw new InvalidOperationException(
                    "Script failed (exit " + r.ExitCode + "): " +
                    (string.IsNullOrWhiteSpace(r.Error) ? r.Output : r.Error).Trim());
        }

        private static RegistryKey HiveRoot(string hive)
        {
            return string.Equals(hive, "HKLM", StringComparison.OrdinalIgnoreCase)
                ? Registry.LocalMachine
                : Registry.CurrentUser;
        }

        private static string ReadValue(string hive, string keyPath, string valueName, string kind)
        {
            using (var key = HiveRoot(hive).OpenSubKey(keyPath, false))
            {
                if (key == null) return null;
                string name = valueName == "(Default)" ? "" : valueName;
                object v = key.GetValue(name);
                if (v == null) return null;
                if (string.Equals(kind, "DWord", StringComparison.OrdinalIgnoreCase))
                {
                    try { return Convert.ToUInt32(v).ToString(); }
                    catch { return v.ToString(); }
                }
                return v.ToString();
            }
        }

        private static void WriteOperation(RegistryOperation op)
        {
            using (var key = HiveRoot(op.Hive).CreateSubKey(op.KeyPath))
            {
                if (key == null)
                    throw new InvalidOperationException("Cannot open registry key: " + op.KeyPath);
                string name = op.ValueName == "(Default)" ? "" : op.ValueName;
                if (op.Data == null)
                {
                    key.DeleteValue(name, false);
                    return;
                }
                if (string.Equals(op.Kind, "DWord", StringComparison.OrdinalIgnoreCase))
                    key.SetValue(name, unchecked((int)uint.Parse(op.Data)), RegistryValueKind.DWord);
                else
                    key.SetValue(name, op.Data, RegistryValueKind.String);
            }
        }
    }
}
