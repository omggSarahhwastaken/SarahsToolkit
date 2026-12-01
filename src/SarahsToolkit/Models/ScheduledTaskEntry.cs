namespace SarahsToolkit.Models
{
    public class ScheduledTaskEntry
    {
        public int Index { get; set; }
        public string Name { get; set; }
        public string Path { get; set; } // TaskPath, e.g. \Microsoft\Windows\...
        public string State { get; set; } // Ready, Running, Disabled, Queued...
        public string LastRun { get; set; }
        public string NextRun { get; set; }
    }
}
