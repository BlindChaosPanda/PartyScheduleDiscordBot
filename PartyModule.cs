using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace PartyBot
{
    public class DateTimeAutocompleteHandler : AutocompleteHandler
    {
        public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
            IInteractionContext context,
            IAutocompleteInteraction autocompleteInteraction,
            IParameterInfo parameter,
            IServiceProvider services)
        {
            var now = DateTime.Now;
            var userInput = autocompleteInteraction.Data.Current.Value?.ToString() ?? "";

            var suggestions = new List<AutocompleteResult>
            {
                new($"In 2 mins ({now.AddMinutes(2):yyyy-MM-dd HH:mm})", value : now.AddMinutes(2).ToString("yyyy-MM-dd HH:mm")),
                new($"In 15 mins ({now.AddMinutes(15):yyyy-MM-dd HH:mm})", value : now.AddMinutes(15).ToString("yyyy-MM-dd HH:mm")),
                new($"In 1 hour ({now.AddHours(1):yyyy-MM-dd HH:mm})", value : now.AddHours(1).ToString("yyyy-MM-dd HH:mm")),
                new($"Tonight 20:00 ({now:yyyy-MM-dd} 20:00)", value : $"{now:yyyy-MM-dd} 20:00"),
                new($"Tomorrow 20:00 ({now.AddDays(1):yyyy-MM-dd} 20:00)", value : $"{now.AddDays(1):yyyy-MM-dd} 20:00")
            };

            // Filter suggestions if the user starts typing, while keeping their custom text editable
            var filtered = suggestions
                .Where(s => s.Value.ToString()!.Contains(userInput, StringComparison.OrdinalIgnoreCase)
                         || s.Name.Contains(userInput, StringComparison.OrdinalIgnoreCase))
                .Take(25);

            return AutocompletionResult.FromSuccess(filtered);
        }
    }

    public class PartyModule : InteractionModuleBase<SocketInteractionContext>
    {
        private static async Task<ITextChannel> GetOrCreateScheduleChannelAsync(SocketGuild guild)
        {
            const string channelName = "game-sessions";

            ITextChannel? channel = guild.TextChannels
                .FirstOrDefault(c => c.Name.Equals(channelName, StringComparison.OrdinalIgnoreCase));

            if (channel == null)
            {
                channel = await guild.CreateTextChannelAsync(channelName, props =>
                {
                    props.Topic = "Upcoming scheduled game sessions.";
                    props.PermissionOverwrites = new List<Overwrite>
                    {
                        new Overwrite(
                            guild.EveryoneRole.Id,
                            PermissionTarget.Role,
                            new OverwritePermissions(
                                viewChannel: PermValue.Allow,
                                readMessageHistory: PermValue.Allow,
                                sendMessages: PermValue.Deny,
                                createPublicThreads: PermValue.Deny,
                                createPrivateThreads: PermValue.Deny
                            )
                        ),
                        new Overwrite(
                            guild.CurrentUser.Id,
                            PermissionTarget.User,
                            new OverwritePermissions(
                                viewChannel: PermValue.Allow,
                                sendMessages: PermValue.Allow,
                                embedLinks: PermValue.Allow,
                                manageMessages: PermValue.Allow
                            )
                        )
                    };
                });
            }
            return channel;
        }

        [SlashCommand("schedule", "Schedule new game session")]
        public async Task ScheduleCommand(
            [Summary(description: "Name of the game")] string gameName,

            [Summary(description: "Date and Time in Riga time (YYYY-MM-DD HH:MM)")]
            [Autocomplete(typeof(DateTimeAutocompleteHandler))] string dateTime,

            [Summary(description: "Maximum number of players (50 max)")][MinValue(2)][MaxValue(50)] int maxPlayers)
        {
            if (!DateTimeOffset.TryParseExact(
                    dateTime,
                    "yyyy-MM-dd HH:mm",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out var parsedTime))
            {
                await RespondAsync("Invalid date/time format! Format: 'YYYY-MM-DD HH:MM'", ephemeral: true);
                return;
            }

            if (parsedTime <= DateTimeOffset.UtcNow)
            {
                await RespondAsync("You can't schedule a session in the past!", ephemeral: true);
                return;
            }

            // Channel creation can take longer than Discord's 3 second limit, so acknowledge first.
            await DeferAsync(ephemeral: true);

            using var db = new BotDbContext();

            // One session per user per server (pending or running).
            var existing = await db.Sessions
                .FirstOrDefaultAsync(s => s.GuildId == Context.Guild.Id && s.CreatorId == Context.User.Id);

            if (existing != null)
            {
                string link = $"https://discord.com/channels/{existing.GuildId}/{existing.ChannelId}/{existing.MessageId}";
                await FollowupAsync(
                    $"You already have an active session: **{existing.GameName}** ({link}).\n" +
                    "Cancel it first, or wait until it ends, before scheduling a new one.",
                    ephemeral: true);
                return;
            }

            long unixSeconds = parsedTime.ToUnixTimeSeconds();

            var embed = new EmbedBuilder()
                .WithTitle(gameName)
                .WithDescription($"Scheduled for: <t:{unixSeconds}:F> (<t:{unixSeconds}:R>)")
                .AddField($"Players (1/{maxPlayers})", $"<@{Context.User.Id}>")
                .Build();

            var component = new ComponentBuilder()
                .WithButton("Join", "party_join", ButtonStyle.Success)
                .WithButton("Leave", "party_leave", ButtonStyle.Danger)
                .WithButton("Cancel", "cancel_schedule", ButtonStyle.Secondary)
                .Build();

            var scheduleChannel = await GetOrCreateScheduleChannelAsync(Context.Guild);
            var message = await scheduleChannel.SendMessageAsync(embed: embed, components: component);

            db.Sessions.Add(new GameSession
            {
                MessageId = message.Id,
                GuildId = Context.Guild.Id,
                ChannelId = scheduleChannel.Id,
                GameName = gameName,
                ScheduledUtc = parsedTime.UtcDateTime,
                MaxPlayers = maxPlayers,
                CreatorId = Context.User.Id,
                PlayerIds = new List<ulong> { Context.User.Id }
            });
            await db.SaveChangesAsync();

            await FollowupAsync($"Session scheduled in <#{scheduleChannel.Id}>!", ephemeral: true);
        }

        [ComponentInteraction("cancel_schedule")]
        public async Task CancelSchedule()
        {
            var component = (SocketMessageComponent)Context.Interaction;

            using var db = new BotDbContext();
            var sess = await db.Sessions.FindAsync(component.Message.Id);

            if (sess == null)
            {
                await RespondAsync("Session not found in database.", ephemeral: true);
                return;
            }

            bool isAdmin = (Context.User as SocketGuildUser)?.GuildPermissions.ManageMessages ?? false;

            if (Context.User.Id != sess.CreatorId && !isAdmin)
            {
                await RespondAsync("Only the schedule creator or an admin can cancel this session.", ephemeral: true);
                return;
            }

            // A started session owns a voice channel; the scheduler removes both
            // once the channel has been empty for a while.
            if (sess.IsStarted)
            {
                await RespondAsync(
                    "This session has already started. It will be removed automatically once the voice channel is empty.",
                    ephemeral: true);
                return;
            }

            db.Sessions.Remove(sess);
            await db.SaveChangesAsync();
            await component.Message.DeleteAsync();
            await RespondAsync("Session canceled.", ephemeral: true);
        }

        [ComponentInteraction("party_join")]
        public async Task JoinParty()
        {
            var component = (SocketMessageComponent)Context.Interaction;

            using var db = new BotDbContext();
            var sess = await db.Sessions.FindAsync(component.Message.Id);

            if (sess == null)
            {
                await RespondAsync("Session not found in database.", ephemeral: true);
                return;
            }

            if (sess.IsStarted)
            {
                await RespondAsync("This session has already started. Ask the organizer if you want to join late.", ephemeral: true);
                return;
            }

            if (sess.PlayerIds.Contains(Context.User.Id))
            {
                await RespondAsync("You are already in this party!", ephemeral: true);
                return;
            }
            if (sess.PlayerIds.Count >= sess.MaxPlayers)
            {
                await RespondAsync("This party is already full!", ephemeral: true);
                return;
            }

            sess.PlayerIds.Add(Context.User.Id);

            string playerMentions = string.Join("\n", sess.PlayerIds.Select(id => $"<@{id}>"));
            var unixSecs = new DateTimeOffset(sess.ScheduledUtc, TimeSpan.Zero).ToUnixTimeSeconds();

            var updatedEmbed = new EmbedBuilder()
                .WithTitle(sess.GameName)
                .WithDescription($"Scheduled for: <t:{unixSecs}:F> (<t:{unixSecs}:R>)")
                .AddField($"Players ({sess.PlayerIds.Count}/{sess.MaxPlayers})", playerMentions)
                .Build();

            await db.SaveChangesAsync();
            await component.UpdateAsync(msg => msg.Embed = updatedEmbed);
        }

        [ComponentInteraction("party_leave")]
        public async Task LeaveParty()
        {
            var component = (SocketMessageComponent)Context.Interaction;

            using var db = new BotDbContext();
            var sess = await db.Sessions.FindAsync(component.Message.Id);

            if (sess == null)
            {
                await RespondAsync("Session not found.", ephemeral: true);
                return;
            }

            if (sess.IsStarted)
            {
                await RespondAsync("This session has already started.", ephemeral: true);
                return;
            }

            if (sess.PlayerIds.Contains(Context.User.Id))
            {
                sess.PlayerIds.Remove(Context.User.Id);
            }
            else
            {
                await RespondAsync("You have not joined this party yet.", ephemeral: true);
                return;
            }

            string playerMentions = sess.PlayerIds.Count > 0
                ? string.Join("\n", sess.PlayerIds.Select(id => $"<@{id}>"))
                : "None yet";

            var unixSecs = new DateTimeOffset(sess.ScheduledUtc, TimeSpan.Zero).ToUnixTimeSeconds();

            var updatedEmbed = new EmbedBuilder()
                .WithTitle(sess.GameName)
                .WithDescription($"Scheduled for: <t:{unixSecs}:F> (<t:{unixSecs}:R>)")
                .AddField($"Players ({sess.PlayerIds.Count}/{sess.MaxPlayers})", playerMentions)
                .Build();

            await db.SaveChangesAsync();
            await component.UpdateAsync(msg => msg.Embed = updatedEmbed);
        }
    }
}