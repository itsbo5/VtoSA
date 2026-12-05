using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;

namespace GTA5toMTA.Web
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            bool openBrowser = args == null || !args.Any(a => string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase));
            int port = FindAvailablePort(5085);
            string url = $"http://127.0.0.1:{port}";

            Console.WriteLine($"GTA5toMTA Web UI running at: {url}");
            Console.WriteLine("Close this window to stop the server.");

            var host = Host.CreateDefaultBuilder(args)
                .UseContentRoot(AppContext.BaseDirectory)
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseWebRoot(System.IO.Path.Combine(AppContext.BaseDirectory, "wwwroot"));
                    webBuilder.UseUrls(url);
                    webBuilder.ConfigureKestrel(opts =>
                    {
                        opts.Limits.MaxRequestBodySize = 2L * 1024 * 1024 * 1024; // 2 GB for RPF packs
                    });
                    webBuilder.UseStartup<Startup>();
                })
                .Build();

            if (openBrowser)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch
                {
                    // Browser auto-open is best-effort
                }
            }

            host.Run();
        }

        private static int FindAvailablePort(int preferred)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, preferred);
                listener.Start();
                listener.Stop();
                return preferred;
            }
            catch
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }
        }
    }
}
