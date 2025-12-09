namespace VideoLabServer.Models
{

    public class StreamConfig
    {
        public string Name { get; set; } = "";

        public int CameraId { get; set; } = 0;
        public string Guid { get; set; } = "";
        public string AttachTo { get; set; } = "";
        public string OutputDir { get; set; } = "";
    }

}