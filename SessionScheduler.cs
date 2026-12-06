using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PartyBot
{
    public class SessionScheduler
    {
        private readonly DiscordSocketClient _client;

        public SessionScheduler(DiscordSocketClient client)
        {
            _client = client;
        }

        public async Task StartAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

            while (await timer.WaitForNextTickAsync())
            {
                if (_client.ConnectionState != ConnectionState.Connected)
                    continue;

                try
                {
                    await CheckAndStartSessionsAsync();
                    await CleanupEmptySessionsAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Scheduler Error] {ex}");
                }
            }
        }

        internal static Embed BuildScheduledCardEmbed(GameSession sess)
        {
            long unixSecs = new DateTimeOffset(sess.ScheduledUtc, TimeSpan.Zero).ToUnixTimeSeconds();
            string playerMentions = sess.PlayerIds.Count > 0
                ? string.Join("\n", sess.PlayerIds.Select(id => $"<@{id}>"))
                : "None yet";

            string desc = string.IsNullOrWhiteSpace(sess.Description)
                ? $"Scheduled for: <t:{unixSecs}:F> (<t:{unixSecs}:R>)"
                : $"{sess.Description}\n\nScheduled for: <t:{unixSecs}:F> (<t:{unixSecs}:R>)";

            return new EmbedBuilder()
                .WithTitle(sess.GameName)
                .WithDescription(desc)
                .AddField($"Players ({sess.PlayerIds.Count}/{sess.MaxPlayers})", playerMentions)
                .Build();
        }

        internal static Embed BuildControlPanelEmbed(GameSession sess)
        {
            string statusText = sess.IsPrivate
                ? "🔒 **Private** (Hidden & Locked for `@everyone`)"
                : sess.IsLocked
                    ? "👀 **Visible (Locked)** (Shown to `@everyone`, join requires approval)"
                    : "🔓 **Public (Unlocked)** (Visible & open to join)";

            return new EmbedBuilder()
                .WithTitle($"🎛️ Voice Control Panel — {sess.GameName}")
                .WithColor(sess.IsPrivate ? Color.DarkPurple : sess.IsLocked ? Color.Gold : Color.Teal)
                .WithDescription($"Only the party owner (<@{sess.CreatorId}>) can use these controls.\n**Current state:** {statusText}")
                .Build();
        }

        internal static MessageComponent BuildControlPanelComponents(GameSession sess)
        {
            return new ComponentBuilder()
                .WithButton("🔒 Private", "vc_state_private", ButtonStyle.Secondary, disabled: sess.IsPrivate)
                .WithButton("👀 Visible (Locked)", "vc_state_visible_locked", ButtonStyle.Primary, disabled: !sess.IsPrivate && sess.IsLocked)
                .WithButton("🔓 Unlock", "vc_state_unlocked", ButtonStyle.Success, disabled: !sess.IsPrivate && !sess.IsLocked)
                .Build();
        }

        internal static Embed BuildStartedCardEmbed(GameSession sess)
        {
            string playerMentions = sess.PlayerIds.Count > 0
                ? string.Join("\n", sess.PlayerIds.Select(id => $"<@{id}>"))
                : "None";

            string infoLine = string.IsNullOrWhiteSpace(sess.Description)
                ? $"Party has started! Voice channel: <#{sess.VoiceChannelId}>\nOrganizer: <@{sess.CreatorId}>"
                : $"{sess.Description}\n\nParty has started! Voice channel: <#{sess.VoiceChannelId}>\nOrganizer: <@{sess.CreatorId}>";

            return new EmbedBuilder()
                .WithTitle($"🟢 [STARTED] {sess.GameName}")
                .WithColor(Color.Green)
                .WithDescription(infoLine)
                .AddField($"Players ({sess.PlayerIds.Count}/{sess.MaxPlayers})", playerMentions)
                .Build();
        }

        internal static MessageComponent BuildStartedCardComponents()
        {
            return new ComponentBuilder()
                .WithButton("Request to join", "join_request", ButtonStyle.Success)
                .WithButton("Cancel", "cancel_schedule", ButtonStyle.Secondary)
                .Build();
        }

        private async Task CheckAndStartSessionsAsync()
        {
            using var db = new BotDbContext();

            var dueSessions = await db.Sessions
                .Where(s => !s.IsStarted && s.ScheduledUtc <= DateTime.UtcNow)
                .ToListAsync();

            foreach (var sess in dueSessions)
            {
                try
                {
                    await StartSessionAsync(db, sess);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Session {sess.MessageId}] Start failed: {ex}");
                }
            }
        }

        private async Task StartSessionAsync(BotDbContext db, GameSession sess)
        {
            var guild = _client.GetGuild(sess.GuildId);
            if (guild == null) return;

            var textChannel = guild.GetTextChannel(sess.ChannelId);

            if (sess.PlayerIds.Count == 0)
            {
                await TryDeleteCardAsync(textChannel, sess.MessageId);
                db.Sessions.Remove(sess);
                await db.SaveChangesAsync();
                return;
            }

            var voiceChannel = await guild.CreateVoiceChannelAsync($"🔒 {sess.GameName}", props =>
            {
                props.UserLimit = sess.MaxPlayers;
            });

            var noAccess = new HashSet<ulong>();

            try
            {
                await voiceChannel.AddPermissionOverwriteAsync(guild.CurrentUser, new OverwritePermissions(
                    viewChannel: PermValue.Allow,
                    connect: PermValue.Allow));

                await voiceChannel.AddPermissionOverwriteAsync(guild.EveryoneRole, new OverwritePermissions(
                    viewChannel: PermValue.Deny,
                    connect: PermValue.Deny));

                foreach (ulong userId in sess.PlayerIds.Union(new[] { sess.CreatorId }))
                {
                    if (!await TryGrantAccessAsync(guild, voiceChannel, userId))
                        noAccess.Add(userId);
                }
            }
            catch
            {
                try { await voiceChannel.DeleteAsync(); } catch { /* ignore */ }
                throw;
            }

            sess.VoiceChannelId = voiceChannel.Id;
            sess.EmptySinceUtc = DateTime.UtcNow;
            sess.IsStarted = true;
            sess.IsPrivate = true;
            sess.IsVisible = false;
            sess.IsLocked = true;

            try
            {
                var panelMessage = await voiceChannel.SendMessageAsync(
                    embed: BuildControlPanelEmbed(sess),
                    components: BuildControlPanelComponents(sess));
                sess.ControlPanelMessageId = panelMessage.Id;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Control Panel Failed] Session {sess.MessageId}: {ex.Message}");
            }

            await db.SaveChangesAsync();

            foreach (ulong playerId in sess.PlayerIds)
            {
                try
                {
                    var user = await _client.GetUserAsync(playerId);
                    if (user != null)
                    {
                        string warning = noAccess.Contains(playerId)
                            ? "\n⚠️ I couldn't give you access to this channel. Ask the organizer or a server admin for help."
                            : "";

                        await user.SendMessageAsync(
                            $"⏰ **{sess.GameName}** on **{guild.Name}** is starting now!\nJoin the private voice channel here: <#{voiceChannel.Id}>{warning}");
                    }
                }
                catch (HttpException ex)
                {
                    Console.WriteLine($"[DM Skipped] Could not DM user {playerId}: {ex.Message}");
                }
            }

            try
            {
                if (textChannel != null && await textChannel.GetMessageAsync(sess.MessageId) is IUserMessage cardMessage)
                {
                    await cardMessage.ModifyAsync(msg =>
                    {
                        msg.Embed = BuildStartedCardEmbed(sess);
                        msg.Components = BuildStartedCardComponents();
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Card Update Failed] Session {sess.MessageId}: {ex.Message}");
            }
        }

        private async Task<bool> TryGrantAccessAsync(SocketGuild guild, IVoiceChannel channel, ulong userId)
        {
            try
            {
                IGuildUser? member = (IGuildUser?)guild.GetUser(userId)
                                     ?? await _client.Rest.GetGuildUserAsync(guild.Id, userId);

                if (member == null || guild.OwnerId == userId || member.GuildPermissions.Administrator)
                    return true;

                await channel.AddPermissionOverwriteAsync(member, new OverwritePermissions(
                    viewChannel: PermValue.Allow,
                    connect: PermValue.Allow));

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Overwrite] Failed for user {userId}: {ex.Message}");
                return false;
            }
        }

        private async Task CleanupEmptySessionsAsync()
        {
            using var db = new BotDbContext();

            var activeSessions = await db.Sessions
                .Where(s => s.IsStarted)
                .ToListAsync();

            bool hasChanges = false;

            foreach (var sess in activeSessions)
            {
                try
                {
                    var guild = _client.GetGuild(sess.GuildId);
                    if (guild == null) continue;

                    var voiceChannel = sess.VoiceChannelId.HasValue
                        ? guild.GetVoiceChannel(sess.VoiceChannelId.Value)
                        : null;

                    if (voiceChannel == null)
                    {
                        await DeleteCardAndSessionAsync(db, guild, sess);
                        hasChanges = true;
                        continue;
                    }

                    if (voiceChannel.ConnectedUsers.Count > 0)
                    {
                        if (sess.EmptySinceUtc != null)
                        {
                            sess.EmptySinceUtc = null;
                            hasChanges = true;
                        }
                    }
                    else if (sess.EmptySinceUtc == null)
                    {
                        sess.EmptySinceUtc = DateTime.UtcNow;
                        hasChanges = true;
                    }
                    else if (DateTime.UtcNow - sess.EmptySinceUtc.Value >= TimeSpan.FromMinutes(5))
                    {
                        await voiceChannel.DeleteAsync();
                        await DeleteCardAndSessionAsync(db, guild, sess);
                        hasChanges = true;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Cleanup] Session {sess.MessageId} failed: {ex.Message}");
                }
            }

            if (hasChanges)
            {
                await db.SaveChangesAsync();
            }
        }

        private static async Task DeleteCardAndSessionAsync(BotDbContext db, SocketGuild guild, GameSession sess)
        {
            var textChannel = guild.GetTextChannel(sess.ChannelId);
            await TryDeleteCardAsync(textChannel, sess.MessageId);
            db.Sessions.Remove(sess);
        }

        private static async Task TryDeleteCardAsync(SocketTextChannel? textChannel, ulong messageId)
        {
            if (textChannel == null) return;

            try
            {
                var cardMessage = await textChannel.GetMessageAsync(messageId);
                if (cardMessage != null)
                    await cardMessage.DeleteAsync();
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMessage)
            {
                // Already deleted
            }
        }
    }
}