using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SarahsToolkit.Services
{
    public class PowerShellResult
    {
        public int ExitCode { get; set; }
        public string Output { get; set; }
        public string Error { get; set; }
    }

    public static class PowerShellRunner
    {
        public static PowerShellResult RunScript(string scriptBody, int timeoutMinutes = 10)
        {
            return RunScript(scriptBody, TimeSpan.FromMinutes(timeoutMinutes));
        }

        public static PowerShellResult RunScript(string scriptBody, TimeSpan timeout)
        {
            string tempDir = Path.Combine(Path.GetTempPath(),
                "sarahstoolkit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string tempFile = Path.Combine(tempDir, "script.ps1");
            try
            {
                using (var fs = new FileStream(tempFile, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs, Encoding.UTF8))
                    writer.Write(scriptBody);
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        "WindowsPowerShell", "v1.0", "powershell.exe"),
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + tempFile + "\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null)
                        return new PowerShellResult { ExitCode = -1, Error = "Failed to start PowerShell." };

                    var output = new StringBuilder();
                    var error = new StringBuilder();
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) output.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) error.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    int waitMs = (int)Math.Min(Math.Max(timeout.TotalMilliseconds, 1000), int.MaxValue);
                    bool exited = p.WaitForExit(waitMs);
                    if (!exited)
                    {
                        try { p.Kill(); } catch { }
                        return new PowerShellResult { ExitCode = 99, Output = output.ToString(), Error = "Timed out." };
                    }
                    p.WaitForExit();
                    return new PowerShellResult
                    {
                        ExitCode = p.ExitCode,
                        Output = output.ToString(),
                        Error = error.ToString()
                    };
                }
            }
            catch (Exception ex)
            {
                return new PowerShellResult { ExitCode = -1, Error = ex.Message };
            }
            finally
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                try { Directory.Delete(tempDir); } catch { }
            }
        }
    }
}
