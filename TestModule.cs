using Discord.Interactions;
using System.Threading.Tasks;

namespace PartyBot
{
    public class TestModule : InteractionModuleBase<SocketInteractionContext>
    {
        [SlashCommand("ping", "Check if the bot is alive")]
        public async Task PingCommand()
        {
            await RespondAsync("Pong!", ephemeral: true);
        }
    }
}