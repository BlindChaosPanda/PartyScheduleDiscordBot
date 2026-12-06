using Microsoft.EntityFrameworkCore;
using System;
using System.IO;

namespace PartyBot
{
    public class BotDbContext : DbContext
    {
        public DbSet<GameSession> Sessions { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder options)
            => options.UseSqlite($"Data Source={Path.Combine(AppContext.BaseDirectory, "partybot.db")}");
    }
}