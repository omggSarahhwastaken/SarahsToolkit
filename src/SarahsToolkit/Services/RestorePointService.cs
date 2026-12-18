using System.Threading.Tasks;

namespace SarahsToolkit.Services
{
    public static class RestorePointService
    {
        private static readonly object Lock = new object();
        private static bool _attempted;
        private static string _lastMessage = "";

        public static string LastMessage
        {
            get { lock (Lock) return _lastMessage; }
        }

        public static string TryCreateOnce()
        {
            lock (Lock)
            {
                if (_attempted) return _lastMessage;
                _attempted = true;
            }
            string message;
            try
            {
                string script =
                    "try { Checkpoint-Computer -Description \"Sarah's Toolkit\" " +
                    "-RestorePointType MODIFY_SETTINGS -ErrorAction Stop; " +
                    "Write-Output 'OK' } " +
                    "catch { Write-Output ('FAIL|' + $_.Exception.Message) }";
                var r = PowerShellRunner.RunScript(script, 5);
                string output = (r.Output ?? "").Trim();
                if (output.StartsWith("OK"))
                    message = "Restore point created.";
                else if (output.StartsWith("FAIL|"))
                    message = "No restore point was made. System Restore may be off, " +
                        "or Windows may be limiting how often restore points can be made. " +
                        "Your change will still go ahead.";
                else
                    message = "No restore point was made. Your change will still go ahead.";
            }
            catch
            {
                message = "No restore point was made. Your change will still go ahead.";
            }
            lock (Lock) _lastMessage = message;
            return message;
        }

        public static Task<string> TryCreateOnceAsync()
        {
            return Task.Run(() => TryCreateOnce());
        }
    }
}
