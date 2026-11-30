using Microsoft.EntityFrameworkCore;
using Myria.Lib.Core.Entities.Characters;
using Myria.Mono.Lib.Characters;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Models;

namespace Myria.Server.MonoRealm.Services;

/// <summary>
/// Reads and writes Mono characters. The character itself is stored as Myria.Lib-format JSON
/// (<see cref="CharacterJson"/>, shared with the client); the columns next to it are kept in step
/// for listing and the operator API. Only this realm ever writes a character.
/// </summary>
public class CharacterStore(MonoRealmDbContext db)
{
    public Task<List<CharacterSummary>> ListAsync(string user) =>
        db.Characters.AsNoTracking()
            .Where(c => c.UserId == user)
            .OrderBy(c => c.CreatedAt)
            .Select(c => new CharacterSummary(c.Name, c.Race, c.Class, c.Level))
            .ToListAsync();

    public Task<int> CountAsync(string user) => db.Characters.CountAsync(c => c.UserId == user);

    /// <summary>Across all accounts, case-insensitive (the column is NOCASE).</summary>
    /// <summary>Taken also when it only differs in accents or case from an existing name.</summary>
    public Task<bool> NameTakenAsync(string name)
    {
        var key = NameKey.For(name);
        return db.Characters.AnyAsync(c => c.Name == name || c.NameKey == key);
    }

    public async Task CreateAsync(string user, Character character)
    {
        var now = DateTime.UtcNow;
        db.Characters.Add(new MonoCharacter
        {
            UserId = user,
            Name = character.Name,
            NameKey = NameKey.For(character.Name),
            CreatedAt = now,
            LastSaved = now,
        }.CopyFrom(character));
        await db.SaveChangesAsync();
    }

    /// <summary>The stored JSON of the account's character, or null.</summary>
    public Task<string?> LoadJsonAsync(string user, string name) =>
        db.Characters.AsNoTracking()
            .Where(c => c.UserId == user && c.Name == name)
            .Select(c => c.Data)
            .FirstOrDefaultAsync();

    public async Task<Character?> LoadAsync(string user, string name) =>
        await LoadJsonAsync(user, name) is { } json ? CharacterJson.Deserialize(json) : null;

    /// <summary>Writes the character's current state; false if it no longer exists (deleted, or the
    /// account was renamed meanwhile).</summary>
    public async Task<bool> SaveAsync(string user, Character character)
    {
        var row = await db.Characters.SingleOrDefaultAsync(c => c.UserId == user && c.Name == character.Name);
        if (row is null) return false;
        row.CopyFrom(character).LastSaved = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return true;
    }

    /// <summary>What the world needs to place a character: its JSON and last position.</summary>
    public async Task<WorldLoad?> LoadForWorldAsync(string user, string name) =>
        await db.Characters.AsNoTracking()
            .Where(c => c.UserId == user && c.Name == name)
            .Select(c => new WorldLoad(c.Name, c.Data, c.PosX, c.PosZ, c.DiscoveredWaypoints, c.VisitedFaces, c.Shop, c.Id))
            .FirstOrDefaultAsync();

    /// <summary>Saves a character from the world (serialized there, under the world's lock); false
    /// if it no longer exists.</summary>
    public async Task<bool> SaveFromWorldAsync(string user, WorldSave save)
    {
        var row = await db.Characters.SingleOrDefaultAsync(c => c.UserId == user && c.Name == save.Name);
        if (row is null) return false;
        row.Race      = save.Race;
        row.Class     = save.Class;
        row.Level     = save.Level;
        row.Data      = save.Json;
        row.PosX      = save.X;
        row.PosZ      = save.Z;
        row.DiscoveredWaypoints = string.Join(",", save.Waypoints);
        row.VisitedFaces        = string.Join(",", save.VisitedFaces);
        row.Shop                = save.Shop;
        row.LastSaved = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return true;
    }

    /// <summary>False if the account has no such character.</summary>
    public async Task<bool> DeleteAsync(string user, string name)
    {
        var row = await db.Characters.SingleOrDefaultAsync(c => c.UserId == user && c.Name == name);
        if (row is null) return false;
        await new GuildStore(db).HandOverLeadsAsync([row.Id]);   // its memberships go with it
        db.Characters.Remove(row);
        await db.SaveChangesAsync();
        return true;
    }
}

/// <summary>A stored character as the world loads it.</summary>
public sealed record WorldLoad(string Name, string Json, float? X, float? Z, string DiscoveredWaypoints, string VisitedFaces,
                               string? Shop = null, int Id = 0)
{
    /// <summary>The discovered waypoints' room ids (unparseable entries skipped).</summary>
    public IEnumerable<int> Waypoints => Ids(DiscoveredWaypoints);

    /// <summary>The navmesh faces it has explored (unparseable entries skipped).</summary>
    public IEnumerable<int> Faces => Ids(VisitedFaces);

    private static IEnumerable<int> Ids(string list) => list
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(s => int.TryParse(s, out int id) ? id : (int?)null)
        .OfType<int>();
}

/// <summary>A character as the world saves it, with its player shop (JSON, or null: none).</summary>
public sealed record WorldSave(string Name, string Race, string Class, int Level, string Json, float X, float Z,
                               IReadOnlyCollection<int> Waypoints, IReadOnlyCollection<int> VisitedFaces,
                               string? Shop = null);

internal static class MonoCharacterMapping
{
    public static MonoCharacter CopyFrom(this MonoCharacter row, Character character)
    {
        row.Race = character.Race;
        row.Class = character.Class;
        row.Level = character.Level;
        row.Data = CharacterJson.Serialize(character);
        return row;
    }
}
