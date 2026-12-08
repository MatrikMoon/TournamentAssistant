using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace TournamentAssistantServer
{
    class Entry
    {
        public static TAServer Server;

        static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += UnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

            // Maintenance modes run a single job and exit, rather than starting the server. They read the same
            // .env configuration, so they can be run in a one-shot container (see the scripts/ folder).
            if (args.Length > 0 && args[0].StartsWith("--"))
            {
                Environment.Exit(RunMaintenance(args));
                return;
            }

            DrawWelcomeMessage();

            Server = new TAServer(args.Length > 0 ? args[0] : null);
            Server.Start(OnServiceCollectionCreated);

            // Block forever
            new AutoResetEvent(false).WaitOne();
        }

        // Handles the --migrate-files / --migrate-replays / --set-tournament-server maintenance modes.
        // Returns a process exit code (0 on success).
        private static int RunMaintenance(string[] args)
        {
            try
            {
                var server = new TAServer();
                switch (args[0])
                {
                    case "--migrate-files":
                        server.RunFileMigration().GetAwaiter().GetResult();
                        return 0;

                    case "--migrate-replays":
                        if (args.Length < 2)
                        {
                            Console.WriteLine("Usage: --migrate-replays <postgres-url>");
                            Console.WriteLine("Imports an old Postgres replay database into the SQLite metadata database and the bucket.");
                            return 1;
                        }
                        server.ImportReplaysFromPostgres(args[1]).GetAwaiter().GetResult();
                        return 0;

                    case "--set-tournament-server":
                        if (args.Length < 3)
                        {
                            Console.WriteLine("Usage: --set-tournament-server <address> <port> [websocketPort] [serverName]");
                            return 1;
                        }

                        var address = args[1];
                        if (!int.TryParse(args[2], out var port))
                        {
                            Console.WriteLine($"Invalid port: {args[2]}");
                            return 1;
                        }

                        var websocketPort = port;
                        if (args.Length >= 4 && !int.TryParse(args[3], out websocketPort))
                        {
                            Console.WriteLine($"Invalid websocket port: {args[3]}");
                            return 1;
                        }

                        var serverName = args.Length >= 5 ? args[4] : null;
                        server.SetTournamentServer(address, port, websocketPort, serverName);
                        return 0;

                    default:
                        Console.WriteLine($"Unknown maintenance mode: {args[0]}");
                        Console.WriteLine("Available: --migrate-files, --migrate-replays <postgres-url>, --set-tournament-server <address> <port> [websocketPort] [serverName]");
                        return 1;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"Maintenance failed: {e.Message}");
                Console.WriteLine(e.StackTrace);
                return 1;
            }
        }

        private static void OnServiceCollectionCreated(IServiceCollection collection)
        {
            // Fire up REST API
            CreateHostFromServices(collection).Run();
        }

        public static IHost CreateHostFromServices(IServiceCollection services)
        {
            var builder = new HostBuilder();

            builder.ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseKestrel(options =>
                {
                    // The one port serves everything: websockets, /api, /live, /swagger, /bks and oauth.
                    // Plain HTTP by default (a reverse proxy terminates TLS); TLS only when TA_USE_TLS is set.
                    options.ListenAnyIP(Server.ListenPort, listenOptions =>
                    {
                        if (Server.UseTls && Server.TlsCertificate != null)
                        {
                            listenOptions.UseHttps(Server.TlsCertificate);
                        }
                    });
                });

                webBuilder.UseStartup<Startup>();
            });

            // Merge in existing services from TAServer
            builder.ConfigureServices(serviceCollection =>
            {
                foreach (var service in services)
                {
                    serviceCollection.Add(service);
                }
            });

            return builder.Build();
        }

        static void DrawWelcomeMessage()
        {
            Console.Clear(); // Clear the console window

            var message = " TA Server ";
            var width = Console.WindowWidth / 2; // Use full console width for the gradient effect
            var leftOffset = Console.WindowWidth / 2 / 2;
            var topOffset = 0;

            if (width < message.Length * 2)
            {
                return;
            }

            // Draw the top border with gradient
            Console.SetCursorPosition(leftOffset, topOffset);
            DrawGradientBorder(width);

            // Prepare the message line
            Console.SetCursorPosition(leftOffset, topOffset + 1);
            Console.Write("▒"); // Padding for left border alignment
            Console.ForegroundColor = ConsoleColor.Red; // Set message color to red
            Console.SetCursorPosition((leftOffset + width / 2) - (message.Length / 2), topOffset + 1);
            Console.Write(message);
            Console.SetCursorPosition(leftOffset + width - 1, topOffset + 1);
            Console.WriteLine("▒"); // Move to the next line
            Console.ResetColor();

            // Draw the bottom border with gradient
            Console.SetCursorPosition(leftOffset, topOffset + 2);
            DrawGradientBorder(width);

            Console.ResetColor(); // Reset to default color
            Console.SetCursorPosition(0, topOffset + 4); // Move cursor below the box
        }

        static void DrawGradientBorder(int width)
        {
            // Define gradient steps - simulate from red, to white, back to red
            ConsoleColor[] gradientColors = new[] { ConsoleColor.Red, ConsoleColor.White, ConsoleColor.Red };

            int sectionWidth = width / gradientColors.Length; // Divide width by the number of colors for even sections

            for (int colorIndex = 0; colorIndex < gradientColors.Length; colorIndex++)
            {
                Console.ForegroundColor = gradientColors[colorIndex];
                for (int i = 0; i < sectionWidth; i++)
                {
                    Console.Write("▒");
                }
            }

            // Fill in any remaining space with the last color
            Console.ForegroundColor = gradientColors[^1]; // ^1 is the last element
            int remainingWidth = width % gradientColors.Length;
            Console.Write(new string('▒', remainingWidth));
        }

        private static void TaskScheduler_UnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            var exception = (Exception)e.Exception;
            Console.WriteLine("Unobserved Task Exception Handler caught : " + exception.Message);
            Console.WriteLine("Stack Trace: " + exception.StackTrace);
        }

        private static void UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var exception = (Exception)e.ExceptionObject;
            Console.WriteLine("Unhandled Exception Handler caught : " + exception.Message);
            Console.WriteLine("Stack Trace: " + exception.StackTrace);
            Console.WriteLine("Runtime terminating: {0}", e.IsTerminating);
        }
    }
}
