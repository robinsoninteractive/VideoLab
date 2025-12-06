
using System.Diagnostics;
using VideoLabServer.Models;

namespace VideoLabServer.Services
{
    public class StreamManager
    {
        private readonly Dictionary<string, StreamState> _active = new();
        private readonly string _ffmpegPath;
        private readonly string _hlsRoot;
        private readonly ILogger<StreamManager> _logger;

        public StreamManager(string ffmpegPath, string hlsRoot, ILogger<StreamManager> logger)
        {
            _ffmpegPath = ffmpegPath;
            _hlsRoot = hlsRoot;
            _logger = logger;
            Directory.CreateDirectory(_hlsRoot);
        }

        public IEnumerable<string> GetActiveNames() => _active.Keys.OrderBy(k => k);

        public StreamState? Get(string name) => _active.TryGetValue(name, out var s) ? s : null;

        public string ResolveOutputDir(string? outputDir, string name)
        {
            return string.IsNullOrWhiteSpace(outputDir)
                ? Path.Combine(_hlsRoot, name)
                : outputDir!;
        }

        public void StartStream(StreamConfig config)
        {
            if (_active.ContainsKey(config.Name))
            {
                _logger.LogInformation("Stream {name} already running.", config.Name);
                return;
            }

            Directory.CreateDirectory(config.OutputDir);

            // Build FFmpeg args for HLS
            // Copying (c:v copy) is faster but can reduce compatibility; using libx264/aac for universal playback.
            var args = string.Join(" ", new[]
            {
                $"-i \"{config.RtspUrl}\"",
                "-rtsp_transport tcp",                    // RTSP over TCP is more reliable on lossy networks
                "-fflags +genpts",                        // ensure PTS generation
                "-c:v libx264 -preset veryfast -c:a aac",
                "-f hls",
                "-hls_time 4",
                "-hls_list_size 10",
                "-hls_flags delete_segments+append_list+omit_endlist",
                $"-hls_segment_filename \"{Path.Combine(config.OutputDir, "segment_%03d.ts")}\"",
                $"\"{Path.Combine(config.OutputDir, "stream.m3u8")}\""
            });

            var psi = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) _logger.LogInformation("[{name}] {line}", config.Name, e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) _logger.LogWarning("[{name}] {line}", config.Name, e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _active[config.Name] = new StreamState
            {
                Name = config.Name,
                OutputDir = config.OutputDir,
                Process = proc,
                StartedAt = DateTimeOffset.UtcNow
            };

            _logger.LogInformation("Started stream {name} → {dir}", config.Name, config.OutputDir);
        }

        /// <summary>
        /// Stop FFmpeg gracefully (send 'q'), then export segments to MP4 as final.mp4.
        /// </summary>
        public string? StopStream(string name)
        {
            if (!_active.TryGetValue(name, out var state) || state.Process is null)
                return null;

            try
            {
                // Graceful stop
                if (!state.Process.HasExited)
                {
                    _logger.LogInformation("Stopping FFmpeg for {name}...", name);
                    try
                    {
                        state.Process.StandardInput.WriteLine("q"); // ask ffmpeg to quit cleanly
                        state.Process.StandardInput.Flush();
                    }
                    catch { /* ignore (stdin may be closed) */ }

                    if (!state.Process.WaitForExit(10_000))
                    {
                        _logger.LogWarning("FFmpeg did not exit in time for {name}; killing process.", name);
                        state.Process.Kill(true);
                        state.Process.WaitForExit();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error stopping FFmpeg for {name}", name);
            }
            finally
            {
                _active.Remove(name);
            }

            var tsFiles = Directory.Exists(state.OutputDir)
                ? Directory.GetFiles(state.OutputDir, "*.ts").OrderBy(f => f).ToArray()
                : Array.Empty<string>();

            if (tsFiles.Length == 0)
            {
                _logger.LogWarning("No TS segments found for {name}; skipping MP4 export.", name);
                return null;
            }

            var concatList = Path.Combine(state.OutputDir, "file_list.txt");
            File.WriteAllLines(concatList, tsFiles.Select(f => $"file '{f.Replace("'", "''")}'"));

            var finalMp4 = Path.Combine(state.OutputDir, "final.mp4");

            // Concat demuxer + copy streams, fix AAC ADTS for MP4 container
            var mergeArgs = string.Join(" ", new[]
            {
                "-f concat -safe 0",
                $"-i \"{concatList}\"",
                "-c copy -bsf:a aac_adtstoasc",
                $"\"{finalMp4}\""
            });

            var merge = Process.Start(new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = mergeArgs,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            merge?.WaitForExit();
            _logger.LogInformation("Exported MP4 for {name} → {file}", name, finalMp4);

            return finalMp4;
        }
    }
}
