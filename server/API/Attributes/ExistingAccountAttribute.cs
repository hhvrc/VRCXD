using Microsoft.AspNetCore.Mvc.Filters;
using VRCX.Common.Errors;
using VRCX.Common.Features.Accounts;

namespace VRCX.API.Attributes;

/// <summary>
/// Answers 404 Account.NotFound, before the action runs, when the route's accountId names no
/// account this server knows. It is the guard the endpoints that read an account's stored data
/// start with; the action itself then only runs for an account that exists.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ExistingAccountAttribute : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var accountId = context.RouteData.Values["accountId"] as string ?? "";
        var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountQueries>();
        if (!await accounts.ExistsAsync(accountId, context.HttpContext.RequestAborted))
        {
            context.Result = AccountError.AccountNotFound.ToObjectResult(context.HttpContext);
            return;
        }
        await next();
    }
}
