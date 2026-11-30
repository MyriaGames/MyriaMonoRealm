using Myria.Server.MonoRealm.Data;

namespace Myria.Server.MonoRealm.Services;

/// <summary>
/// Gives characters and guilds from before <see cref="NameKey"/> existed their key (it can't be
/// computed in SQL). If two old names already collide ("Émile" and "emile"), only the oldest gets
/// the key and the others keep none (SQLite's unique index allows any number of NULLs), so start-up
/// never fails on the unique index. New names are always checked against the key.
/// </summary>
public static class NameKeyBackfill
{
    /// <returns>The names left without a key because an older one already has it.</returns>
    public static List<string> Run(MonoRealmDbContext db)
    {
        var skipped = new List<string>();
        var charKeys = db.Characters.Where(c => c.NameKey != null).Select(c => c.NameKey!).ToHashSet();
        foreach (var c in db.Characters.Where(c => c.NameKey == null).OrderBy(c => c.Id).ToList())
        {
            var key = NameKey.For(c.Name);
            if (charKeys.Add(key)) c.NameKey = key; else skipped.Add(c.Name);
        }
        var guildKeys = db.Guilds.Where(g => g.NameKey != null).Select(g => g.NameKey!).ToHashSet();
        foreach (var g in db.Guilds.Where(g => g.NameKey == null).OrderBy(g => g.Id).ToList())
        {
            var key = NameKey.For(g.Name);
            if (guildKeys.Add(key)) g.NameKey = key; else skipped.Add(g.Name);
        }
        db.SaveChanges();
        return skipped;
    }
}
