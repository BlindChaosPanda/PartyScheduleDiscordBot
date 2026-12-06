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
        private const int MaxStartAttempts = 3;

        // The creator overwrite that includes Manage Channel / Manage Roles is what kept
        // failing with 50013. Leave this false unless you want to experiment with it again.
        // (If it is true and Discord refuses it, the code falls back to View + Connect.)
        private static readonly bool GrantCreatorManagePermissions = false;

        private readonly DiscordSocketClient _client;

        // Counts failed start attempts per session (MessageId) so a broken session
        // doesn't retry forever and spam the server with channels.
        private readonly Dictionary<ulong, int> _startFailures = new();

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

        // ------------------------------------------------------------------
        // Starting sessions
        // ------------------------------------------------------------------

        private async Task CheckAndStartSessionsAsync()
        {
            using var db = new BotDbContext();

            var dueSessions = await db.Sessions
                .Where(s => !s.IsStarted && s.ScheduledUtc <= DateTime.UtcNow)
                .ToListAsync();

            foreach (var sess in dueSessions)
            {
                if (_startFailures.TryGetValue(sess.MessageId, out int failures) && failures >= MaxStartAttempts)
                    continue;

                try
                {
                    await StartSessionAsync(db, sess);
                    _startFailures.Remove(sess.MessageId);
                }
                catch (Exception ex)
                {
                    int attempts = failures + 1;
                    _startFailures[sess.MessageId] = attempts;

                    Console.WriteLine(
                        $"[Session {sess.MessageId}] Failed to start (attempt {attempts}/{MaxStartAttempts}): {ex.Message}");

                    if (attempts >= MaxStartAttempts)
                        await GiveUpOnSessionAsync(db, sess, ex);
                }
            }
        }

        private async Task StartSessionAsync(BotDbContext db, GameSession sess)
        {
            var guild = _client.GetGuild(sess.GuildId);
            if (guild == null) return;

            var textChannel = guild.GetTextChannel(sess.ChannelId);

            // Nobody in the party: just remove the card and the session.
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

            // Players the bot could not grant access to (reported in their DM).
            var noAccess = new HashSet<ulong>();

            try
            {
                // 1. Bot first, so it never loses access to its own channel.
                //    Manage Channel / Manage Roles come from the bot's role already.
                await voiceChannel.AddPermissionOverwriteAsync(guild.CurrentUser, new OverwritePermissions(
                    viewChannel: PermValue.Allow,
                    connect: PermValue.Allow));

                // 2. Hide the channel from everyone else.
                await voiceChannel.AddPermissionOverwriteAsync(guild.EveryoneRole, new OverwritePermissions(
                    viewChannel: PermValue.Deny,
                    connect: PermValue.Deny));

                // 3. Players and creator. A failure for one user does not abort the session.
                foreach (ulong userId in sess.PlayerIds.Union(new[] { sess.CreatorId }))
                {
                    bool ok = await ApplyUserOverwriteAsync(guild, voiceChannel, userId, userId == sess.CreatorId);
                    if (!ok) noAccess.Add(userId);
                }
            }
            catch
            {
                // Critical step failed: don't leave a half-configured channel behind.
                try { await voiceChannel.DeleteAsync(); } catch { /* ignore */ }
                throw;
            }

            // Save state right away so a failure in the DMs / card edit below
            // can never cause a duplicate voice channel on the next tick.
            sess.VoiceChannelId = voiceChannel.Id;
            sess.EmptySinceUtc = DateTime.UtcNow;
            sess.IsStarted = true;
            await db.SaveChangesAsync();

            // DMs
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
                catch (Exception ex)
                {
                    Console.WriteLine($"[DM Error] User {playerId}: {ex.Message}");
                }
            }

            // Update the card
            try
            {
                if (textChannel != null && await textChannel.GetMessageAsync(sess.MessageId) is IUserMessage cardMessage)
                {
                    string playerMentions = string.Join("\n", sess.PlayerIds.Select(id => $"<@{id}>"));

                    var startedEmbed = new EmbedBuilder()
                        .WithTitle($"🟢 [STARTED] {sess.GameName}")
                        .WithColor(Color.Green)
                        .WithDescription($"Party has successfully started!")
                        .AddField($"Players ({sess.PlayerIds.Count}/{sess.MaxPlayers})", playerMentions)
                        .Build();

                    await cardMessage.ModifyAsync(msg =>
                    {
                        msg.Embed = startedEmbed;
                        msg.Components = new ComponentBuilder().Build();
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Card Update Failed] Session {sess.MessageId}: {ex.Message}");
            }
        }

        /// <summary>
        /// Grants a user View + Connect on the channel.
        /// Returns true if the user has access (or doesn't need an overwrite), false if the grant failed.
        /// </summary>
        private async Task<bool> ApplyUserOverwriteAsync(SocketGuild guild, IVoiceChannel channel, ulong userId, bool isCreator)
        {
            try
            {
                // The member cache is not guaranteed to hold everyone (no GuildMembers intent),
                // so fall back to REST.
                IGuildUser? member = (IGuildUser?)guild.GetUser(userId)
                                     ?? await _client.Rest.GetGuildUserAsync(guild.Id, userId);

                if (member == null) return true; // left the server

                // Owner and Administrators see every channel regardless of overwrites.
                if (guild.OwnerId == userId || member.GuildPermissions.Administrator)
                    return true;

                if (isCreator && GrantCreatorManagePermissions)
                {
                    try
                    {
                        await channel.AddPermissionOverwriteAsync(member, new OverwritePermissions(
                            viewChannel: PermValue.Allow,
                            connect: PermValue.Allow,
                            manageChannel: PermValue.Allow,
                            manageRoles: PermValue.Allow));
                        return true;
                    }
                    catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.MissingPermissions)
                    {
                        Console.WriteLine(
                            $"[Overwrite] Creator {userId}: management permissions refused, falling back to View + Connect.");
                    }
                }

                await channel.AddPermissionOverwriteAsync(member, new OverwritePermissions(
                    viewChannel: PermValue.Allow,
                    connect: PermValue.Allow));

                Console.WriteLine($"[Overwrite] OK for {userId} (creator={isCreator})");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Overwrite] Failed for {userId} (creator={isCreator}): {ex.Message}");
                LogRoleDiagnostics(guild, userId);
                return false;
            }
        }

        /// <summary>Cache-only diagnostics. Never throws, so it can't break the caller.</summary>
        private static void LogRoleDiagnostics(SocketGuild guild, ulong userId)
        {
            try
            {
                var bot = guild.CurrentUser;
                string botRoles = string.Join(", ", bot.Roles.Select(r => $"{r.Name}({r.Position})"));

                var member = guild.GetUser(userId);
                string userRoles = member == null
                    ? "member not cached"
                    : string.Join(", ", member.Roles.Select(r => $"{r.Name}({r.Position})"));

                Console.WriteLine($"   Bot roles: {botRoles}; bot ManageRoles={bot.GuildPermissions.ManageRoles}");
                Console.WriteLine($"   User roles: {userRoles}");
            }
            catch
            {
                // diagnostics only
            }
        }

        /// <summary>
        /// After repeated failures: remove the card and session (so the creator isn't blocked
        /// by the one-session limit forever) and tell the creator.
        /// </summary>
        private async Task GiveUpOnSessionAsync(BotDbContext db, GameSession sess, Exception ex)
        {
            try
            {
                var guild = _client.GetGuild(sess.GuildId);
                if (guild != null)
                    await TryDeleteCardAsync(guild.GetTextChannel(sess.ChannelId), sess.MessageId);

                db.Sessions.Remove(sess);
                await db.SaveChangesAsync();
                _startFailures.Remove(sess.MessageId);

                var creator = await _client.GetUserAsync(sess.CreatorId);
                if (creator != null)
                {
                    await creator.SendMessageAsync(
                        $"⚠️ I couldn't start **{sess.GameName}** and removed it ({ex.Message}). " +
                        "Please check my permissions on the server and schedule it again.");
                }
            }
            catch (Exception inner)
            {
                Console.WriteLine($"[Session {sess.MessageId}] Cleanup after failure also failed: {inner.Message}");
            }
        }

        // ------------------------------------------------------------------
        // Cleanup
        // ------------------------------------------------------------------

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

                    // Channel was deleted manually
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
                    else
                    {
                        if (sess.EmptySinceUtc == null)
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

        /// <summary>
        /// Deletes the schedule card; silently ignores the case where it is already gone.
        /// </summary>
        private static async Task TryDeleteCardAsync(SocketTextChannel? textChannel, ulong messageId)
        {
            if (textChannel == null) return;

            try
            {
                var cardMessage = await textChannel.GetMessageAsync(messageId);
                if (cardMessage != null)
                {
                    await cardMessage.DeleteAsync();
                }
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMessage)
            {
                // Already deleted by a moderator, nothing to do.
            }
        }
    }
}