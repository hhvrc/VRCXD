using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using VRCX.API.Attributes;
using VRCX.Common.Features.Memos;
using VRCX.Common.Features.Notes;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Notes;

public sealed class CopyNotesToMemosBody
{
    [Required]
    public required string[] UserIds { get; set; }
}

/// <summary>
/// The account's VRChat notes as one list, and keeping some of them as VRCX memos. Both work on
/// what is stored; the note on VRChat is never changed here.
/// </summary>
[Tags("Accounts")]
[ApiVersion("1")]
public sealed class NotesController(NoteQueries notes, MemoStore memos) : AccountControllerBase
{
    /// <summary>Every user the account keeps a VRChat note on, friend or not, with their memo and when they were last seen.</summary>
    /// <response code="200">The users</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/user-notes")]
    [ProducesResponseType<NotedUser[]>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [ExistingAccount]
    [MapToApiVersion("1")]
    public async Task<IActionResult> ListUserNotes([FromRoute] string accountId, CancellationToken cancellationToken) =>
        Ok(await notes.ListAsync(accountId, cancellationToken));

    /// <summary>
    /// Copy the account's notes on these users into their memos. An existing memo is kept and gets
    /// the note at its end; the VRChat note stays. Users without a note are ignored.
    /// </summary>
    /// <response code="200">How many memos were written, already held their note, or had no room for it</response>
    /// <response code="404">No such account</response>
    [HttpPost("{accountId}/user-notes/copy-to-memos")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<MemoCopyResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [ExistingAccount]
    [MapToApiVersion("1")]
    public async Task<IActionResult> CopyNotesToMemos([FromRoute] string accountId, [FromBody] CopyNotesToMemosBody body, CancellationToken cancellationToken) =>
        Ok(await memos.AppendUserMemosAsync(await notes.NotesOnAsync(accountId, body.UserIds, cancellationToken), cancellationToken));
}
