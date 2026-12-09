using Discord;
using Discord.Interactions;
using Discord.Net;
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
        public override Task<AutocompletionResult> GenerateSuggestionsAsync(
            IInteractionContext context,
            IAutocompleteInteraction autocompleteInteraction,
            IParameterInfo parameter,
            IServiceProvider services)
        {
            var rigaZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Riga");
            var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, rigaZone);
            var userInput = autocompleteInteraction.Data.Current.Value?.ToString() ?? "";

            var suggestions = new List<AutocompleteResult>
            {
                new($"In 2 mins ({now.AddMinutes(2):yyyy-MM-dd HH:mm})", now.AddMinutes(2).ToString("yyyy-MM-dd HH:mm")),
                new($"In 15 mins ({now.AddMinutes(15):yyyy-MM-dd HH:mm})", now.AddMinutes(15).ToString("yyyy-MM-dd HH:mm")),
                new($"In 1 hour ({now.AddHours(1):yyyy-MM-dd HH:mm})", now.AddHours(1).ToString("yyyy-MM-dd HH:mm")),
                new($"Tonight 20:00 ({now:yyyy-MM-dd} 20:00)", $"{now:yyyy-MM-dd} 20:00"),
                new($"Tomorrow 20:00 ({now.AddDays(1):yyyy-MM-dd} 20:00)", $"{now.AddDays(1):yyyy-MM-dd} 20:00")
            };

            var filtered = suggestions
                .Where(s => s.Value.ToString()!.Contains(userInput, StringComparison.OrdinalIgnoreCase)
                         || s.Name.Contains(userInput, StringComparison.OrdinalIgnoreCase))
                .Take(25);

            return Task.FromResult(AutocompletionResult.FromSuccess(filtered));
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
                    props.Topic = "Upcoming scheduled sessions & events.";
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

        [SlashCommand("schedule", "Schedule a new session or event")]
        public async Task ScheduleCommand(
            [Summary("title", "Title of the session or event (e.g., game or 'Cinema evening')")] string title,

            [Summary("datetime", "Date and Time in Riga time (YYYY-MM-DD HH:MM)")]
            [Autocomplete(typeof(DateTimeAutocompleteHandler))] string dateTime,

            [Summary("max-players", "Maximum number of participants (2-50)")][MinValue(2)][MaxValue(50)] int maxPlayers,

            [Summary("description", "Optional details (e.g., 'Bring snacks!')")] string? description = null)
        {
            var rigaZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Riga");

            if (!DateTime.TryParseExact(
                    dateTime,
                    "yyyy-MM-dd HH:mm",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var localDateTime))
            {
                await RespondAsync("Invalid date/time format! Format: 'YYYY-MM-DD HH:MM'", ephemeral: true);
                return;
            }

            var parsedTime = new DateTimeOffset(localDateTime, rigaZone.GetUtcOffset(localDateTime));

            if (parsedTime <= DateTimeOffset.UtcNow)
            {
                await RespondAsync("You can't schedule a session in the past!", ephemeral: true);
                return;
            }

            await DeferAsync(ephemeral: true);

            using var db = new BotDbContext();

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

            var session = new GameSession
            {
                GuildId = Context.Guild.Id,
                ChannelId = 0,
                GameName = title,
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
                ScheduledUtc = parsedTime.UtcDateTime,
                MaxPlayers = maxPlayers,
                CreatorId = Context.User.Id,
                PlayerIds = new List<ulong> { Context.User.Id }
            };

            var component = new ComponentBuilder()
                .WithButton("Join", "party_join", ButtonStyle.Success)
                .WithButton("Leave", "party_leave", ButtonStyle.Danger)
                .WithButton("Cancel", "cancel_schedule", ButtonStyle.Secondary)
                .Build();

            var scheduleChannel = await GetOrCreateScheduleChannelAsync(Context.Guild);
            var message = await scheduleChannel.SendMessageAsync(
                embed: SessionScheduler.BuildScheduledCardEmbed(session),
                components: component);

            session.MessageId = message.Id;
            session.ChannelId = scheduleChannel.Id;

            db.Sessions.Add(session);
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

            bool isAdmin = (Context.User as SocketGuildUser)?.GuildPermissions.Administrator ?? false;

            if (Context.User.Id != sess.CreatorId && !isAdmin)
            {
                await RespondAsync("Only the party owner or a server admin can cancel this session.", ephemeral: true);
                return;
            }

            if (sess.IsStarted && sess.VoiceChannelId.HasValue)
            {
                var voiceChannel = Context.Guild.GetVoiceChannel(sess.VoiceChannelId.Value);
                if (voiceChannel != null)
                {
                    try
                    {
                        await voiceChannel.DeleteAsync();
                    }
                    catch (HttpException) { /* already deleted */ }
                }
            }

            db.Sessions.Remove(sess);
            await db.SaveChangesAsync();

            try
            {
                await component.Message.DeleteAsync();
            }
            catch (HttpException) { /* already deleted */ }

            await RespondAsync("Session canceled and cleaned up.", ephemeral: true);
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
                await RespondAsync("This session has already started. Use 'Request to join' instead.", ephemeral: true);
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
            await db.SaveChangesAsync();
            await component.UpdateAsync(msg => msg.Embed = SessionScheduler.BuildScheduledCardEmbed(sess));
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

            await db.SaveChangesAsync();
            await component.UpdateAsync(msg => msg.Embed = SessionScheduler.BuildScheduledCardEmbed(sess));
        }

        // ------------------------------------------------------------------
        // Owner-Only Voice Channel Control Panel
        // ------------------------------------------------------------------

        [ComponentInteraction("vc_state_private")]
        public Task SetVoicePrivate() => UpdateVoiceStateAsync(isPrivate: true, isVisible: false, isLocked: true);

        [ComponentInteraction("vc_state_visible_locked")]
        public Task SetVoiceVisibleLocked() => UpdateVoiceStateAsync(isPrivate: false, isVisible: true, isLocked: true);

        [ComponentInteraction("vc_state_unlocked")]
        public Task SetVoiceUnlocked() => UpdateVoiceStateAsync(isPrivate: false, isVisible: true, isLocked: false);

        private async Task UpdateVoiceStateAsync(bool isPrivate, bool isVisible, bool isLocked)
        {
            var component = (SocketMessageComponent)Context.Interaction;

            using var db = new BotDbContext();
            var sess = await db.Sessions.FirstOrDefaultAsync(s => s.VoiceChannelId == component.Channel.Id);

            if (sess == null || !sess.VoiceChannelId.HasValue)
            {
                await RespondAsync("Active session for this voice channel was not found.", ephemeral: true);
                return;
            }

            if (Context.User.Id != sess.CreatorId)
            {
                await RespondAsync("Only the party owner can change the voice channel controls.", ephemeral: true);
                return;
            }

            var voiceChannel = Context.Guild.GetVoiceChannel(sess.VoiceChannelId.Value);
            if (voiceChannel == null)
            {
                await RespondAsync("Voice channel no longer exists.", ephemeral: true);
                return;
            }

            bool isUnlocked = !isPrivate && !isLocked;

            PermValue everyoneView = isPrivate ? PermValue.Deny : (isVisible ? PermValue.Allow : PermValue.Deny);
            PermValue everyoneConnect = isUnlocked ? PermValue.Allow : PermValue.Deny;

            await voiceChannel.AddPermissionOverwriteAsync(
                Context.Guild.EveryoneRole,
                new OverwritePermissions(viewChannel: everyoneView, connect: everyoneConnect));

            if (isUnlocked)
            {
                await voiceChannel.ModifyAsync(props => props.UserLimit = (int?)null);
            }
            else if (isPrivate)
            {
                foreach (ulong playerId in sess.PlayerIds.Union(new[] { sess.CreatorId }))
                {
                    try
                    {
                        IGuildUser? member = (IGuildUser?)Context.Guild.GetUser(playerId)
                                             ?? await Context.Client.Rest.GetGuildUserAsync(Context.Guild.Id, playerId);

                        if (member != null && Context.Guild.OwnerId != playerId && !member.GuildPermissions.Administrator)
                        {
                            await voiceChannel.AddPermissionOverwriteAsync(member, new OverwritePermissions(
                                viewChannel: PermValue.Allow,
                                connect: PermValue.Allow));
                        }
                    }
                    catch
                    {
                        // Ignore individual overwrite errors
                    }
                }

                int targetLimit = Math.Clamp(Math.Max(sess.MaxPlayers, sess.PlayerIds.Count), 1, 99);
                sess.MaxPlayers = targetLimit;
                await voiceChannel.ModifyAsync(props => props.UserLimit = targetLimit);
            }
            else
            {
                int targetLimit = Math.Clamp(Math.Max(sess.MaxPlayers, sess.PlayerIds.Count), 1, 99);
                sess.MaxPlayers = targetLimit;
                await voiceChannel.ModifyAsync(props => props.UserLimit = targetLimit);
            }

            sess.IsPrivate = isPrivate;
            sess.IsVisible = isVisible;
            sess.IsLocked = isLocked;
            await db.SaveChangesAsync();

            await RefreshStartedCardAsync(sess);

            await component.UpdateAsync(msg =>
            {
                msg.Embed = SessionScheduler.BuildControlPanelEmbed(sess);
                msg.Components = SessionScheduler.BuildControlPanelComponents(sess);
            });
        }

        // ------------------------------------------------------------------
        // Late Join Requests ("Request to join" -> "Accept" / "Decline")
        // ------------------------------------------------------------------

        [ComponentInteraction("join_request")]
        public async Task RequestToJoin()
        {
            var component = (SocketMessageComponent)Context.Interaction;

            using var db = new BotDbContext();
            var sess = await db.Sessions.FindAsync(component.Message.Id);

            if (sess == null || !sess.IsStarted || !sess.VoiceChannelId.HasValue)
            {
                await RespondAsync("This session is no longer active.", ephemeral: true);
                return;
            }

            if (sess.PlayerIds.Contains(Context.User.Id))
            {
                await RespondAsync("You already have access to this party!", ephemeral: true);
                return;
            }

            var voiceChannel = Context.Guild.GetVoiceChannel(sess.VoiceChannelId.Value);
            if (voiceChannel == null)
            {
                await RespondAsync("The voice channel for this session no longer exists.", ephemeral: true);
                return;
            }

            string capacityNote = sess.PlayerIds.Count >= sess.MaxPlayers
                ? "\n*Party is currently at max size — accepting will increase max capacity.*"
                : "";

            var reqEmbed = new EmbedBuilder()
                .WithTitle("🙋 Late Join Request")
                .WithColor(Color.Orange)
                .WithDescription($"<@{Context.User.Id}> wants to join **{sess.GameName}**.\nParty owner: <@{sess.CreatorId}>{capacityNote}")
                .AddField("Current Roster", $"{sess.PlayerIds.Count}/{sess.MaxPlayers}")
                .Build();

            var reqComponents = new ComponentBuilder()
                .WithButton("Accept", $"join_accept:{Context.User.Id}", ButtonStyle.Success)
                .WithButton("Decline", $"join_decline:{Context.User.Id}", ButtonStyle.Danger)
                .Build();

            await voiceChannel.SendMessageAsync(
                text: $"<@{sess.CreatorId}>",
                embed: reqEmbed,
                components: reqComponents);

            await RespondAsync($"Join request sent to <@{sess.CreatorId}> inside <#{voiceChannel.Id}>!", ephemeral: true);
        }

        [ComponentInteraction("join_accept:*")]
        public async Task AcceptJoinRequest(string requesterIdRaw)
        {
            var component = (SocketMessageComponent)Context.Interaction;

            if (!ulong.TryParse(requesterIdRaw, out ulong requesterId))
            {
                await RespondAsync("Invalid join request.", ephemeral: true);
                return;
            }

            using var db = new BotDbContext();
            var sess = await db.Sessions.FirstOrDefaultAsync(s => s.VoiceChannelId == component.Channel.Id);

            if (sess == null || !sess.VoiceChannelId.HasValue)
            {
                await RespondAsync("Session not found.", ephemeral: true);
                return;
            }

            if (Context.User.Id != sess.CreatorId)
            {
                await RespondAsync("Only the party owner can accept or decline join requests.", ephemeral: true);
                return;
            }

            var voiceChannel = Context.Guild.GetVoiceChannel(sess.VoiceChannelId.Value);
            if (voiceChannel == null)
            {
                await RespondAsync("Voice channel no longer exists.", ephemeral: true);
                return;
            }

            IGuildUser? targetUser = (IGuildUser?)Context.Guild.GetUser(requesterId)
                                    ?? await Context.Client.Rest.GetGuildUserAsync(Context.Guild.Id, requesterId);

            if (targetUser != null)
            {
                await voiceChannel.AddPermissionOverwriteAsync(targetUser, new OverwritePermissions(
                    viewChannel: PermValue.Allow,
                    connect: PermValue.Allow));
            }

            bool rosterChanged = false;
            if (!sess.PlayerIds.Contains(requesterId))
            {
                sess.PlayerIds.Add(requesterId);
                rosterChanged = true;
            }

            int desiredMax = Math.Clamp(Math.Max(sess.MaxPlayers, sess.PlayerIds.Count), 1, 99);
            if (desiredMax > sess.MaxPlayers)
            {
                sess.MaxPlayers = desiredMax;
                rosterChanged = true;

                try
                {
                    await voiceChannel.ModifyAsync(props => props.UserLimit = sess.MaxPlayers);
                }
                catch (HttpException) { /* ignore user limit sync issues */ }
            }

            if (rosterChanged)
            {
                await db.SaveChangesAsync();
                await RefreshStartedCardAsync(sess);
            }

            var acceptedEmbed = new EmbedBuilder()
                .WithTitle("✅ Join Request Accepted")
                .WithColor(Color.Green)
                .WithDescription($"<@{requesterId}> was granted access to <#{voiceChannel.Id}> by <@{Context.User.Id}> (Roster: {sess.PlayerIds.Count}/{sess.MaxPlayers}).")
                .Build();

            await component.UpdateAsync(msg =>
            {
                msg.Content = null;
                msg.Embed = acceptedEmbed;
                msg.Components = new ComponentBuilder().Build();
            });
        }

        [ComponentInteraction("join_decline:*")]
        public async Task DeclineJoinRequest(string requesterIdRaw)
        {
            var component = (SocketMessageComponent)Context.Interaction;

            if (!ulong.TryParse(requesterIdRaw, out ulong requesterId))
            {
                await RespondAsync("Invalid join request.", ephemeral: true);
                return;
            }

            using var db = new BotDbContext();
            var sess = await db.Sessions.FirstOrDefaultAsync(s => s.VoiceChannelId == component.Channel.Id);

            if (sess == null)
            {
                await RespondAsync("Session not found.", ephemeral: true);
                return;
            }

            if (Context.User.Id != sess.CreatorId)
            {
                await RespondAsync("Only the party owner can accept or decline join requests.", ephemeral: true);
                return;
            }

            var declinedEmbed = new EmbedBuilder()
                .WithTitle("❌ Join Request Declined")
                .WithColor(Color.Red)
                .WithDescription($"<@{requesterId}>'s request was declined by <@{Context.User.Id}>.")
                .Build();

            await component.UpdateAsync(msg =>
            {
                msg.Content = null;
                msg.Embed = declinedEmbed;
                msg.Components = new ComponentBuilder().Build();
            });
        }

        private async Task RefreshStartedCardAsync(GameSession sess)
        {
            try
            {
                var scheduleChannel = Context.Guild.GetTextChannel(sess.ChannelId);
                if (scheduleChannel != null && await scheduleChannel.GetMessageAsync(sess.MessageId) is IUserMessage cardMessage)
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
                // Ignore card refresh issues
            }
        }
    }
}