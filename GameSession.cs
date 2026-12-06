using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace PartyBot
{
    public class GameSession
    {
        [Key]
        public ulong MessageId { get; set; }
        public ulong GuildId { get; set; }
        public ulong ChannelId { get; set; }
        public string GameName { get; set; } = "";
        public string? Description { get; set; }
        public DateTime ScheduledUtc { get; set; }
        public int MaxPlayers { get; set; }
        public bool IsStarted { get; set; } = false;
        public List<ulong> PlayerIds { get; set; } = new();
        public ulong CreatorId { get; set; }
        public ulong? VoiceChannelId { get; set; }
        public DateTime? EmptySinceUtc { get; set; }
        public bool IsPrivate { get; set; } = true;
        public bool IsVisible { get; set; } = false;
        public bool IsLocked { get; set; } = true;
        public ulong ControlPanelMessageId { get; set; }
    }
}