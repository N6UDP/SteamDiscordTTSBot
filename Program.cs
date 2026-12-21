using NetCord;
using NetCord.Gateway;
using NetCord.Rest;
using System;
using System.Threading.Tasks;
using System.Configuration;
using System.Collections.Generic;
using System.Linq;

namespace DiscordBotTTS
{
    public class Program
    {
        private GatewayClient _client;
        private RestClient _restClient;
        private CommandHandler _ch;

        public static void Main(string[] args)
            => new Program().MainAsync().GetAwaiter().GetResult();

        public async Task MainAsync()
        {
            // Set up cleanup handlers for graceful shutdown
            Console.CancelKeyPress += (sender, e) =>
            {
                Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Ctrl+C received, shutting down gracefully...");
                e.Cancel = true; // Prevent immediate termination
                TTSModule.CleanupCoquiServer();
                TTSModule.CleanupPocketTTSServer();
                MumbleModule.Cleanup();
                Environment.Exit(0);
            };

            AppDomain.CurrentDomain.ProcessExit += (sender, e) =>
            {
                Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Application exiting, cleaning up...");
                TTSModule.CleanupCoquiServer();
                TTSModule.CleanupPocketTTSServer();
                MumbleModule.Cleanup();
            };

            try
            {
                Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Starting bot initialization...");

                _ = MonitorSteamAsync();

                _ = bool.TryParse(ConfigurationManager.AppSettings.Get("EnableMessageContent"), out bool useMessageContent);

                var intents = useMessageContent ? GatewayIntents.AllNonPrivileged | GatewayIntents.MessageContent : GatewayIntents.AllNonPrivileged;

                var botToken = ConfigurationManager.AppSettings.Get("BotToken");

                if (string.IsNullOrEmpty(botToken))
                {
                    Console.WriteLine("ERROR: Bot token is null or empty. Check your App.config file.");
                    return;
                }

                Console.WriteLine($"Bot token found, length: {botToken.Length}");
                Console.WriteLine($"Intents: {intents}");
                Console.WriteLine($"Message content enabled: {useMessageContent}");

                // Initialize the TTS module
                slashtts = new TTSModule();

                var token = new BotToken(botToken);
                _restClient = new RestClient(token);

                // Wire up the Steam Guard -> Discord bridge so Steam login can prompt
                // for a Steam Guard code in Discord when needed.
                SteamGuardBridge.Rest = _restClient;
                if (ulong.TryParse(ConfigurationManager.AppSettings.Get("SteamGuard_DiscordChannelId"), out var steamGuardChannelId))
                    SteamGuardBridge.PromptChannelId = steamGuardChannelId;

                // Set the RestClient for the slash command TTS module
                slashtts.SetRestClient(_restClient);
                _client = new GatewayClient(token, new GatewayClientConfiguration { Intents = intents });

                _client.Ready += Client_Ready;

                // Log gateway disconnects. NetCord auto-reconnects recoverable
                // disconnects internally (args.Reconnect == true); a false value
                // means a fatal close (e.g. invalid token) that will NOT reconnect.
                _client.Disconnect += args =>
                {
                    if (args.Reconnect)
                        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Discord gateway disconnected; NetCord will attempt to reconnect...");
                    else
                        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Discord gateway disconnected and will NOT reconnect (likely invalid BotToken or a fatal gateway error). Check your App.config.");
                    return ValueTask.CompletedTask;
                };

                _client.InteractionCreate += async interaction =>
                {
                    Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Interaction received from {interaction.User.Username}");
                    if (interaction is SlashCommandInteraction slashCommand)
                    {
                        await SlashCommandHandler(slashCommand);
                    }
                };

                _ch = new CommandHandler(_client, _restClient);
                await _ch.InstallCommandsAsync();

                // Start Coqui TTS server if configured for server mode
                TTSModule.LoadEngineSwitch();
                await TTSModule.InitializeCoquiServerAsync();

                // Start PocketTTS server if enabled
                await TTSModule.InitializePocketTTSServerAsync();

                // Initialize Mumble connection if enabled
                await MumbleModule.InitializeAsync();

                // Retry the initial gateway connection with capped exponential backoff
                // so a transient network/DNS failure at startup doesn't kill the bot.
                // (Once connected, NetCord handles steady-state reconnection itself.)
                int discordAttempt = 0;
                while (true)
                {
                    try
                    {
                        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Starting NetCord client...");
                        await _client.StartAsync();
                        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - NetCord client started successfully!");
                        break;
                    }
                    catch (Exception ex)
                    {
                        discordAttempt++;
                        var delay = Backoff.Compute(discordAttempt);
                        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Failed to connect to Discord (attempt {discordAttempt}): {ex.Message}. Retrying in {delay.TotalSeconds:F0} seconds...");
                        await Task.Delay(delay);
                    }
                }

                // Block this task until the program is closed.
                await Task.Delay(-1);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - FATAL ERROR: {ex.Message}");
                Console.WriteLine($"Stack trace: {ex.StackTrace}");
            }
        }

        private static async Task MonitorSteamAsync()
        {
            try
            {
                await Steam.RunSteamTask();
                Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Steam background task stopped.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Steam background task failed: {ex}");
            }
        }

        public async ValueTask Client_Ready(ReadyEventArgs eventArgs)
        {
            Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Bot is READY!");
            Console.WriteLine($"Logged in as: {eventArgs.User.Username} (ID: {eventArgs.User.Id})");
            Console.WriteLine($"Connected to {_client.Cache.Guilds.Count} guilds");

            // The gateway is up, so the Steam Guard bridge can now deliver prompts.
            SteamGuardBridge.DiscordReady = true;

            foreach (var guild in _client.Cache.Guilds.Values)
            {
                Console.WriteLine($"  - {guild.Name} (ID: {guild.Id})");
            }

            Dictionary<string, (string description, List<ApplicationCommandOptionProperties> options)> commands = new Dictionary<string, (string, List<ApplicationCommandOptionProperties>)>()
            {
                {"help", ("Gets command help", new List<ApplicationCommandOptionProperties>())},
                {"link", ("Link Steam account to Discord", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "steamid", "Your Steam ID") { Required = true },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "voice", "TTS Voice (optional)") { Required = false },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.Integer, "rate", "Speech rate (-10 to 10)") { Required = false }
                })},
                {"unlink", ("Unlink Steam account from Discord", new List<ApplicationCommandOptionProperties>())},
                {"verify", ("Verify your current link status", new List<ApplicationCommandOptionProperties>())},
                {"join", ("Join voice channel", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.Channel, "channel", "Voice channel to join (optional)") { Required = false }
                })},
                {"leave", ("Leave voice channel", new List<ApplicationCommandOptionProperties>())},
                {"voices", ("List available TTS voices", new List<ApplicationCommandOptionProperties>())},
                {"changevoice", ("Change TTS voice", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "voice", "Voice name") { Required = true }
                })},
                {"changerate", ("Change speech rate", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.Integer, "rate", "Speech rate (-10 to 10)") { Required = true }
                })},
                {"changeserver", ("Change server", new List<ApplicationCommandOptionProperties>())},
                {"say", ("Send a TTS message directly from Discord", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "message", "The message to speak") { Required = true }
                })},
                {"uploadvoice", ("Upload a PocketTTS or Piper voice", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "name", "Name for the custom voice") { Required = true },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.Attachment, "file", "A .wav, .mp3, .safetensors, or .zip voice file") { Required = true },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.Boolean, "truncate", "Truncate long audio") { Required = false },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.Integer, "lsd_decode_steps", "Number of generation steps") { Required = false },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "temperature", "Temperature for generation") { Required = false },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "noise_clamp", "Noise clamp value") { Required = false },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "eos_threshold", "EOS threshold") { Required = false },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.Integer, "frames_after_eos", "Frames to generate after EOS") { Required = false },
                })},
                {"renamevoice", ("Rename a custom voice", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "oldname", "Current voice name") { Required = true },
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "newname", "New voice name") { Required = true }
                })},
                {"deletevoice", ("Delete a custom voice", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "name", "Voice name to delete") { Required = true }
                })},
                {"customvoices", ("List all custom voices", new List<ApplicationCommandOptionProperties>())},
                {"destination", ("Change where TTS audio is sent (discord/mumble/both)", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "target", "Destination: discord, mumble, or both") { Required = true }
                })},
                {"mumblestatus", ("Show Mumble connection status", new List<ApplicationCommandOptionProperties>())},
                {"mumblejoin", ("Move the bot to a Mumble channel", new List<ApplicationCommandOptionProperties>
                {
                    new ApplicationCommandOptionProperties(ApplicationCommandOptionType.String, "channel", "Mumble channel name to join") { Required = true }
                })}
            };

            List<SlashCommandProperties> builtCommands = new List<SlashCommandProperties>();
            foreach ((var command, (var description, var options)) in commands)
            {
                var commandData = new SlashCommandProperties(command, description)
                {
                    Options = options
                };
                builtCommands.Add(commandData);
            }

            Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Registering {builtCommands.Count} slash commands...");

            foreach (var guild in _client.Cache.Guilds.Values)
            {
                try
                {
                    foreach (var prop in builtCommands)
                    {
                        await _restClient.CreateGuildApplicationCommandAsync(guild.Id, guild.Id, prop);
                        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Registered /{prop.Name} command for guild {guild.Name}");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Error registering commands for guild {guild.Name}: {ex.Message}");
                }
            }
        }

        private TTSModule slashtts;

        private async Task SlashCommandHandler(SlashCommandInteraction command)
        {
            Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Slash command received: {command.Data.Name} from {command.User.Username}");

            try
            {
                var textChannel = command.Channel as TextChannel;
                var userId = command.User.Id;
                var username = command.User.Username;
                var guildId = command.GuildId.Value;
                var commandName = command.Data.Name;

                // Send immediate response to acknowledge the interaction
                await command.SendResponseAsync(InteractionCallback.Message($"Processing {commandName} command..."));

                // Handle special case commands that need slash-specific logic
                if (commandName == "help")
                {
                    await slashtts.Help(textChannel);
                    return;
                }

                // Handle join command with special voice channel parsing
                if (commandName == "join")
                {
                    var channelOption = command.Data.Options?.FirstOrDefault(o => o.Name == "channel")?.Value;
                    ulong? voiceChannelId = null;

                    if (channelOption != null && ulong.TryParse(channelOption.ToString(), out ulong channelId))
                    {
                        voiceChannelId = channelId;
                    }

                    await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, null, voiceChannelId);
                    return;
                }

                // Handle link command with special parameter parsing
                if (commandName == "link")
                {
                    var steamIdStr = command.Data.Options?.FirstOrDefault(o => o.Name == "steamid")?.Value?.ToString();
                    var voice = command.Data.Options?.FirstOrDefault(o => o.Name == "voice")?.Value?.ToString() ?? "Microsoft David";
                    var rateObj = command.Data.Options?.FirstOrDefault(o => o.Name == "rate")?.Value;
                    var rate = rateObj != null ? Convert.ToInt32(rateObj) : 0;

                    if (steamIdStr != null && ulong.TryParse(steamIdStr, out ulong steamId))
                    {
                        // Create fake args array for the shared handler
                        string[] args = { "tts", "link", steamIdStr, voice, rate.ToString() };
                        await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, args);
                    }
                    else
                    {
                        await textChannel.SendMessageAsync(new MessageProperties { Content = "Invalid Steam ID provided." });
                    }
                    return;
                }

                // Handle changevoice command with special parameter parsing
                if (commandName == "changevoice")
                {
                    var voice = command.Data.Options?.FirstOrDefault(o => o.Name == "voice")?.Value?.ToString();
                    if (voice != null)
                    {
                        // Create fake args array for the shared handler
                        string[] args = { "tts", "changevoice", voice };
                        await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, args);
                    }
                    else
                    {
                        await textChannel.SendMessageAsync(new MessageProperties { Content = "Voice name is required." });
                    }
                    return;
                }

                // Handle changerate command with special parameter parsing
                if (commandName == "changerate")
                {
                    var rateObj = command.Data.Options?.FirstOrDefault(o => o.Name == "rate")?.Value;
                    if (rateObj != null)
                    {
                        var rate = Convert.ToInt32(rateObj);
                        // Create fake args array for the shared handler
                        string[] args = { "tts", "changerate", rate.ToString() };
                        await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, args);
                    }
                    else
                    {
                        await textChannel.SendMessageAsync(new MessageProperties { Content = "Rate value is required." });
                    }
                    return;
                }

                // Handle commands that don't need special parameter parsing
                switch (commandName)
                {
                    case "voices":
                    case "unlink":
                    case "verify":
                    case "leave":
                    case "changeserver":
                    case "customvoices":
                        await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username);
                        break;
                    case "say":
                        var sayMessage = command.Data.Options?.FirstOrDefault(o => o.Name == "message")?.Value?.ToString();
                        if (sayMessage != null)
                        {
                            string[] args = { "tts", "say", sayMessage };
                            await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, args);
                        }
                        else
                        {
                            await textChannel.SendMessageAsync(new MessageProperties { Content = "Message is required." });
                        }
                        break;
                    case "uploadvoice":
                        var voiceName = command.Data.Options?.FirstOrDefault(o => o.Name == "name")?.Value?.ToString();
                        var fileAttachmentId = command.Data.Options?.FirstOrDefault(o => o.Name == "file")?.Value?.ToString();
                        string uploadUrl = null;
                        string uploadFileName = null;
                        if (fileAttachmentId != null && command.Data.ResolvedData?.Attachments != null)
                        {
                            if (ulong.TryParse(fileAttachmentId, out ulong attId) && command.Data.ResolvedData.Attachments.TryGetValue(attId, out var resolvedAtt))
                            {
                                uploadUrl = resolvedAtt.Url;
                                uploadFileName = resolvedAtt.FileName;
                            }
                        }
                        if (voiceName != null)
                        {
                            // Build args array with optional export-voice flags
                            var uploadArgs = new List<string> { "tts", "uploadvoice", voiceName };

                            var truncateOpt = command.Data.Options?.FirstOrDefault(o => o.Name == "truncate")?.Value;
                            if (truncateOpt != null && Convert.ToBoolean(truncateOpt)) uploadArgs.Add("--truncate");

                            var lsdOpt = command.Data.Options?.FirstOrDefault(o => o.Name == "lsd_decode_steps")?.Value;
                            if (lsdOpt != null) { uploadArgs.Add("--lsd-decode-steps"); uploadArgs.Add(Convert.ToInt32(lsdOpt).ToString()); }

                            var tempOpt = command.Data.Options?.FirstOrDefault(o => o.Name == "temperature")?.Value?.ToString();
                            if (tempOpt != null) { uploadArgs.Add("--temperature"); uploadArgs.Add(tempOpt); }

                            var ncOpt = command.Data.Options?.FirstOrDefault(o => o.Name == "noise_clamp")?.Value?.ToString();
                            if (ncOpt != null) { uploadArgs.Add("--noise-clamp"); uploadArgs.Add(ncOpt); }

                            var etOpt = command.Data.Options?.FirstOrDefault(o => o.Name == "eos_threshold")?.Value?.ToString();
                            if (etOpt != null) { uploadArgs.Add("--eos-threshold"); uploadArgs.Add(etOpt); }

                            var faeOpt = command.Data.Options?.FirstOrDefault(o => o.Name == "frames_after_eos")?.Value;
                            if (faeOpt != null) { uploadArgs.Add("--frames-after-eos"); uploadArgs.Add(Convert.ToInt32(faeOpt).ToString()); }

                            await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, uploadArgs.ToArray(),
                                attachmentUrl: uploadUrl, attachmentFileName: uploadFileName);
                        }
                        else
                        {
                            await textChannel.SendMessageAsync(new MessageProperties { Content = "Voice name is required." });
                        }
                        break;
                    case "renamevoice":
                        var oldName = command.Data.Options?.FirstOrDefault(o => o.Name == "oldname")?.Value?.ToString();
                        var newName = command.Data.Options?.FirstOrDefault(o => o.Name == "newname")?.Value?.ToString();
                        if (oldName != null && newName != null)
                        {
                            string[] args = { "tts", "renamevoice", oldName, newName };
                            await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, args);
                        }
                        else
                        {
                            await textChannel.SendMessageAsync(new MessageProperties { Content = "Both old and new voice names are required." });
                        }
                        break;
                    case "deletevoice":
                        var deleteVoiceName = command.Data.Options?.FirstOrDefault(o => o.Name == "name")?.Value?.ToString();
                        if (deleteVoiceName != null)
                        {
                            string[] args = { "tts", "deletevoice", deleteVoiceName };
                            await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, args);
                        }
                        else
                        {
                            await textChannel.SendMessageAsync(new MessageProperties { Content = "Voice name is required." });
                        }
                        break;
                    case "destination":
                        var destTarget = command.Data.Options?.FirstOrDefault(o => o.Name == "target")?.Value?.ToString();
                        if (destTarget != null)
                        {
                            string[] args = { "tts", "destination", destTarget };
                            await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, args);
                        }
                        else
                        {
                            await textChannel.SendMessageAsync(new MessageProperties { Content = "Destination is required (discord, mumble, or both)." });
                        }
                        break;
                    case "mumblestatus":
                        await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username);
                        break;
                    case "mumblejoin":
                        var mumbleChannel = command.Data.Options?.FirstOrDefault(o => o.Name == "channel")?.Value?.ToString();
                        if (mumbleChannel != null)
                        {
                            string[] args = { "tts", "mumblejoin", mumbleChannel };
                            await _ch.HandleTTSCommandAsync(commandName, textChannel, guildId, userId, username, args);
                        }
                        else
                        {
                            await textChannel.SendMessageAsync(new MessageProperties { Content = "Mumble channel name is required." });
                        }
                        break;
                    default:
                        await textChannel.SendMessageAsync(new MessageProperties { Content = $"Unknown command: {commandName}" });
                        break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - Error handling slash command: {ex.Message}");
                try
                {
                    if (command.Channel is TextChannel errorTextChannel)
                    {
                        await errorTextChannel.SendMessageAsync(new MessageProperties { Content = "An error occurred while processing the command." });
                    }
                }
                catch { }
            }
        }


    }

}
