using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Myria.Lib.Core.Models;
using Myria.Mono.Lib.Characters;
using Myria.Server.MonoRealm.Models;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.Controllers;

/// <summary>
/// The account's characters on this realm (P1). The client only ever sends name, race and class:
/// the realm builds the character with the same rules the client uses offline
/// (<see cref="CharacterCreation"/>), and everything a character gains later comes from play.
/// Ownership is the JWT's username.
/// </summary>
[ApiController]
[Route("api/characters")]
[Authorize]
[EnableRateLimiting("authenticated")]
public class CharactersController(CharacterStore characters, BanService bans, World.WorldHost world) : ControllerBase
{
    private string User_ => User.Identity!.Name!;

    // ── GET /api/characters ── the character list
    [HttpGet]
    public async Task<ActionResult<List<CharacterSummary>>> List() => await characters.ListAsync(User_);

    // ── GET /api/characters/{name} ── the full character, in Myria.Lib's save format
    [HttpGet("{name}")]
    public async Task<IActionResult> Load(string name)
    {
        if (await RejectIfCharacterBannedAsync(name) is { } banned) return banned;
        var json = await characters.LoadJsonAsync(User_, name);
        return json is null ? NotFound() : Content(json, "application/json");
    }

    // ── POST /api/characters ── create from name + race + class
    [HttpPost]
    public async Task<IActionResult> Create(CreateCharacterRequest req)
    {
        var name = req.Name.Trim();
        switch (CharacterCreation.CheckName(name))
        {
            case CharacterCreation.NameProblem.None: break;
            case CharacterCreation.NameProblem.TooLong:
                return Problem("name_too_long", $"Names have at most {CharacterCreation.MaxNameLength} characters.");
            default:
                return Problem("name_invalid", "Names use letters, digits, '_' and '-' only.");
        }
        if (!CharacterCreation.IsSelectableRace(req.Race))
            return Problem("race_invalid", "Unknown race.");
        if (!CharacterCreation.IsSelectableClass(req.Race, req.Class))
            return Problem("class_invalid", "This class can't be chosen (for this race).");
        if (await characters.CountAsync(User_) >= UserAccount.MaxCharacters)
            return Problem("too_many", $"You already have the maximum of {UserAccount.MaxCharacters} characters on this realm.",
                StatusCodes.Status409Conflict);
        if (await characters.NameTakenAsync(name))
            return Problem("name_taken", "That character name is already taken.", StatusCodes.Status409Conflict);

        var character = CharacterCreation.CreateNew(name, req.Race, req.Class);
        try
        {
            await characters.CreateAsync(User_, character);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            // Two creates with the same name at once: the unique index decides.
            return Problem("name_taken", "That character name is already taken.", StatusCodes.Status409Conflict);
        }
        return CreatedAtAction(nameof(Load), new { name },
            new CharacterSummary(character.Name, character.Race, character.Class, character.Level));
    }

    // ── DELETE /api/characters/{name} ──
    [HttpDelete("{name}")]
    public async Task<IActionResult> Delete(string name)
    {
        // Deleting a banned character would be a way to shed the ban.
        if (await RejectIfCharacterBannedAsync(name) is { } banned) return banned;
        // Not while it's being played (e.g. from another PC): the session would play on with a
        // character that no longer exists (the classic realm's V02-011 rule).
        if (world.Online().Any(o => string.Equals(o.User, User_, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(o.Character, name, StringComparison.OrdinalIgnoreCase)))
            return Conflict(new { code = "in_play", message = "This character is in the world right now. Leave the world with it first." });
        return await characters.DeleteAsync(User_, name) ? NoContent() : NotFound();
    }

    private async Task<IActionResult?> RejectIfCharacterBannedAsync(string name)
    {
        if (await bans.GetActiveCharacterBanAsync(User_, name) is not { } ban) return null;
        return StatusCode(StatusCodes.Status403Forbidden, new
        {
            code = "CharacterBanned",
            message = "This character is banned" +
                      (Bans.IsPermanent(ban.Until) ? "." : $" until {ban.Until:u}.") +
                      (string.IsNullOrEmpty(ban.Reason) ? "" : $" Reason: {ban.Reason}"),
            bannedUntil = Bans.IsPermanent(ban.Until) ? (DateTime?)null : ban.Until,
            reason = ban.Reason
        });
    }

    /// <summary>A refusal the client can map to its own text by <paramref name="code"/>.</summary>
    private ObjectResult Problem(string code, string message, int status = StatusCodes.Status400BadRequest) =>
        StatusCode(status, new { code, message });
}
