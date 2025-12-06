using System.Diagnostics;

namespace VideoLabServer.Models
{

    public class StreamState
    {
        public string Name { get; set; } = "";
        public string OutputDir { get; set; } = "";
        public Process? Process { get; set; }
        public DateTimeOffset StartedAt { get; set; }
    }

}