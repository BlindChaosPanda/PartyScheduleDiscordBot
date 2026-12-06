using Discord.Interactions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
