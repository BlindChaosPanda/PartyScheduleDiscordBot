using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using PartyBot;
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
            ?? throw new System.Exception("Bot token not found!");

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
        System.Console.WriteLine(msg.ToString());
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
                System.Console.WriteLine($"[Interaction] {result.Error}: {result.ErrorReason}");
        }
        catch (System.Exception ex)
        {
            System.Console.WriteLine($"[Interaction Error] {ex}");
        }
    }
}