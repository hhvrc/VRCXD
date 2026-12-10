using Microsoft.AspNetCore.Mvc;
using VRCX.Common.Problems;

namespace VRCX.Common;

/// <summary>The base of every controller: how a problem, and what a feature handed back, become the response.</summary>
public abstract class VrcxControllerBase : ControllerBase
{
    /// <summary>The problem as the response, with its status.</summary>
    [NonAction]
    public ObjectResult Problem(VrcxProblem problem) => problem.ToObjectResult(HttpContext);

    /// <summary>204 when a write succeeded, else its problem.</summary>
    [NonAction]
    protected IActionResult Done(VrcxProblem? problem) => problem is null ? NoContent() : Problem(problem);

    /// <summary>What a feature handed back, as the response: 200 with the value, 204 for a read that found nothing, else the problem.</summary>
    [NonAction]
    protected IActionResult Answer<T>(Result<T> result) => result switch
    {
        VrcxProblem problem => Problem(problem),
        null => NoContent(),
        T value => Ok(value),
    };

    /// <summary>The same with the value shaped for the response first.</summary>
    [NonAction]
    protected IActionResult Answer<T>(Result<T> result, Func<T, IActionResult> found) where T : notnull => result switch
    {
        VrcxProblem problem => Problem(problem),
        T value => found(value),
    };

    /// <summary>The same with the value read for the response from what the feature handed back, as an activity period is.</summary>
    [NonAction]
    protected async Task<IActionResult> AnswerAsync<T, TValue>(Result<T> result, Func<T, Task<TValue>> found) where T : notnull => result switch
    {
        VrcxProblem problem => Problem(problem),
        T value => Ok(await found(value)),
    };

    /// <summary>The same when reading the value can fail too, as a timeline's bucket can.</summary>
    [NonAction]
    protected async Task<IActionResult> AnswerAsync<T, TValue>(Result<T> result, Func<T, Task<Result<TValue>>> found) where T : notnull => result switch
    {
        VrcxProblem problem => Problem(problem),
        T value => Answer(await found(value)),
    };
}
