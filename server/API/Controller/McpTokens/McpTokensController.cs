using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using VRCX.API.Attributes;
using VRCX.Common.Features.McpTokens;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.McpTokens;

/// <summary>
/// The tokens that let an assistant read one account over /1/mcp. They are managed with the
/// server's own API token; a token made here does not open these endpoints.
/// </summary>
[Tags("MCP tokens")]
[ApiVersion("1")]
public sealed class McpTokensController(McpTokenStore tokens) : AccountControllerBase
{
    /// <summary>The account's tokens, newest first, expired ones included, and whether the server serves MCP at all.</summary>
    /// <response code="200">The tokens, without their secrets</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/mcp-tokens")]
    [ExistingAccount]
    [ProducesResponseType<McpTokenList>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> List([FromRoute] string accountId, CancellationToken cancellationToken) =>
        Ok(await tokens.ListAsync(accountId, cancellationToken));

    /// <summary>Makes a token for this account. The secret is in this answer only.</summary>
    /// <response code="200">The token and its secret</response>
    /// <response code="400">The name or the number of days was refused</response>
    /// <response code="404">No such account</response>
    /// <response code="409">The account has as many tokens as it may</response>
    [HttpPost("{accountId}/mcp-tokens")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<McpTokenIssued>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> Create([FromRoute] string accountId, [FromBody] McpTokenCreate body, CancellationToken cancellationToken) =>
        Answer(await tokens.CreateAsync(accountId, body, cancellationToken));

    /// <summary>Gives a token a new secret and expiry. The old secret stops working at once.</summary>
    /// <response code="200">The token and its new secret</response>
    /// <response code="400">The number of days was refused</response>
    /// <response code="404">The account has no such token</response>
    [HttpPost("{accountId}/mcp-tokens/{id:guid}/rotate")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<McpTokenIssued>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> Rotate([FromRoute] string accountId, [FromRoute] Guid id, [FromBody] McpTokenRotate body, CancellationToken cancellationToken) =>
        Answer(await tokens.RotateAsync(accountId, id, body, cancellationToken));

    /// <summary>Revokes a token. It stops working at once and is gone from the list.</summary>
    /// <response code="204">Revoked</response>
    /// <response code="404">The account has no such token</response>
    [HttpDelete("{accountId}/mcp-tokens/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> Revoke([FromRoute] string accountId, [FromRoute] Guid id, CancellationToken cancellationToken) =>
        Done(await tokens.RevokeAsync(accountId, id, cancellationToken));
}
