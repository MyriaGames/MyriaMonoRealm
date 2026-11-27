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
    public Task<bool> NameTakenAsync(string name) => db.Characters.AnyAsync(c => c.Name == name);

    public async Task CreateAsync(string user, Character character)
    {
        var now = DateTime.UtcNow;
        db.Characters.Add(new MonoCharacter
        {
            UserId = user,
            Name = character.Name,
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

    /// <summary>False if the account has no such character.</summary>
    public async Task<bool> DeleteAsync(string user, string name)
    {
        var row = await db.Characters.SingleOrDefaultAsync(c => c.UserId == user && c.Name == name);
        if (row is null) return false;
        db.Characters.Remove(row);
        await db.SaveChangesAsync();
        return true;
    }
}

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
