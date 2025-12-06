namespace VideoLabServer.Models
{
    
// For dynamic start via POST /start (body)
    public class StartRequest
    {
        public string Name { get; set; } = "";
        public string RtspUrl { get; set; } = "";
        public string? OutputDir { get; set; }  // optional; defaults to HlsRoot\Name
    }

}