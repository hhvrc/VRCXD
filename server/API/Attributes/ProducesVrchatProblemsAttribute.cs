using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using VRCX.Common.Problems;

namespace VRCX.API.Attributes;

/// <summary>
/// Documents the two problems of an action that runs a VRChat call with the account's session:
/// 409 when the account has no live session, and 502 when VRChat refused. It stands for the pair
/// of ProducesResponseType attributes and adds exactly those to the action, so the API description
/// is the same as with the pair written out.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ProducesVrchatProblemsAttribute : Attribute, IActionModelConvention
{
    public void Apply(ActionModel action)
    {
        action.Filters.Add(new ProducesResponseTypeAttribute<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson));
        action.Filters.Add(new ProducesResponseTypeAttribute<VrcxProblem>(StatusCodes.Status502BadGateway, MediaTypeNames.Application.ProblemJson));
    }
}
