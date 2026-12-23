using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Helper
{
    /// <summary>--thumbnails: one JPEG per monitor, scaled to max width, POSTed as protobuf ThumbnailResult.</summary>
    public static class Thumbnails
    {
        public const int JpegQuality = 70;

        public static Size ScaleSize(int width, int height, int maxWidth)
        {
            if (width <= maxWidth) return new Size(width, height);
            return new Size(maxWidth, Math.Max(1, (int)Math.Round((double)height * maxWidth / width)));
        }

        /// <summary>Captures every monitor; a failed monitor is skipped and reported in Error (the others are still sent).</summary>
        public static ThumbnailResult Build(string requestId, IList<MonitorInfo> monitors, Func<MonitorInfo, Bitmap> capture, int maxWidth)
        {
            var result = new ThumbnailResult { RequestId = requestId ?? "" };
            foreach (var m in monitors)
            {
                try
                {
                    using (var full = capture(m))
                        result.Thumbnails.Add(new MonitorThumbnail
                        {
                            Index = m.Index, Width = m.Width, Height = m.Height,
                            Jpeg = ByteString.CopyFrom(ScaleToJpeg(full, maxWidth)),
                        });
                }
                catch (Exception ex)
                {
                    Log.Error("Thumbnail capture failed for monitor " + m.Index, ex);
                    result.Error = new Error { Code = "capture_failed", Message = "모니터 " + (m.Index + 1) + " 캡처 실패: " + ex.Message, RequestId = result.RequestId };
                }
            }
            return result;
        }

        public static byte[] ScaleToJpeg(Bitmap full, int maxWidth)
        {
            var size = ScaleSize(full.Width, full.Height, maxWidth);
            using (var small = new Bitmap(size.Width, size.Height))
            {
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(full, 0, 0, size.Width, size.Height);
                }
                return JpegCodec.Encode(small, JpegQuality);
            }
        }

        public static Bitmap CaptureScreen(MonitorInfo m)
        {
            var bmp = new Bitmap(m.Width, m.Height);
            try
            {
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(m.X, m.Y, 0, 0, bmp.Size);
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }

        /// <summary>Returns the process exit code: 0 = uploaded, 1 = upload failed.</summary>
        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage] // network I/O against the real server
        public static async Task<int> RunAsync(HelperOptions o)
        {
            var result = Build(o.RequestId, Monitors.Enumerate(), CaptureScreen, o.MaxWidth);
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (req, cert, chain, errors) => CertPinning.Validate(cert, errors, o.Pin),
            };
            if (o.Proxy != null) { handler.Proxy = new WebProxy(o.Proxy); handler.UseProxy = true; }
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) })
            using (var body = new ByteArrayContent(result.ToByteArray()))
            {
                body.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Session", o.Token);
                using (var response = await http.PostAsync(o.ThumbnailUri, body).ConfigureAwait(false))
                {
                    if (response.IsSuccessStatusCode) return 0;
                    Log.Warn("Thumbnail upload rejected: HTTP " + (int)response.StatusCode);
                    return 1;
                }
            }
        }
    }
}
