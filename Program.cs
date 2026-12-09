using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using PartyBot;
using System;
using System.Reflection;
using System.Threading.Tasks;

public class Program
{
    private static DiscordSocketClient _client = null!;
    private static InteractionService _interactions = null!;
    private static bool _modulesLoaded;

    public static async Task Main()
    {
        string token = Environment.GetEnvironmentVariable("DISCORD_TOKEN")
            ?? throw new Exception("Bot token not found!");

        var config = new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates
        };

        _client = new DiscordSocketClient(config);
        _client.Log += Log;
        _client.Ready += ReadyAsync;

        _interactions = new InteractionService(_client.Rest);
        _interactions.Log += Log;

        _client.InteractionCreated += HandleInteractionAsync;
        _client.UserVoiceStateUpdated += HandleUserVoiceStateUpdatedAsync;

        using (var db = new BotDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }

        await _client.LoginAsync(TokenType.Bot, token);
        await _client.StartAsync();

        var scheduler = new SessionScheduler(_client);
        _ = scheduler.StartAsync();

        await Task.Delay(-1);
    }

    private static Task Log(LogMessage msg)
    {
        Console.WriteLine(msg.ToString());
        return Task.CompletedTask;
    }

    private static async Task ReadyAsync()
    {
        if (_modulesLoaded) return;
        _modulesLoaded = true;

        await _interactions.AddModulesAsync(Assembly.GetEntryAssembly(), null);
        await _interactions.RegisterCommandsGloballyAsync();
    }

    private static async Task HandleInteractionAsync(SocketInteraction interaction)
    {
        try
        {
            var context = new SocketInteractionContext(_client, interaction);
            var result = await _interactions.ExecuteCommandAsync(context, null);

            if (!result.IsSuccess)
                Console.WriteLine($"[Interaction] {result.Error}: {result.ErrorReason}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Interaction Error] {ex}");
        }
    }

    private static async Task HandleUserVoiceStateUpdatedAsync(
        SocketUser user,
        SocketVoiceState oldState,
        SocketVoiceState newState)
    {
        if (user.IsBot) return;

        if (newState.VoiceChannel == null || oldState.VoiceChannelId == newState.VoiceChannelId)
            return;

        ulong guildId = newState.VoiceChannel.Guild.Id;
        ulong joinedChannelId = newState.VoiceChannel.Id;

        using var db = new BotDbContext();
        var sess = await db.Sessions.FirstOrDefaultAsync(s =>
            s.IsStarted &&
            s.GuildId == guildId &&
            s.VoiceChannelId == joinedChannelId);

        // Only recruit automatically while the channel is unlocked (open)
        if (sess == null || sess.IsPrivate || sess.IsLocked)
            return;

        if (!sess.PlayerIds.Contains(user.Id))
        {
            sess.PlayerIds.Add(user.Id);

            if (sess.PlayerIds.Count > sess.MaxPlayers)
                sess.MaxPlayers = Math.Min(sess.PlayerIds.Count, 99);

            await db.SaveChangesAsync();

            try
            {
                var guild = _client.GetGuild(sess.GuildId);
                var textChannel = guild?.GetTextChannel(sess.ChannelId);
                if (textChannel != null && await textChannel.GetMessageAsync(sess.MessageId) is IUserMessage cardMessage)
                {
                    await cardMessage.ModifyAsync(msg =>
                    {
                        msg.Embed = SessionScheduler.BuildStartedCardEmbed(sess);
                        msg.Components = SessionScheduler.BuildStartedCardComponents();
                    });
                }
            }
            catch
            {
                // Ignore card update errors
            }
        }
    }
}