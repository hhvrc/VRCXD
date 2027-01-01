using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common;
using VRCX.Common.Authentication;

namespace VRCX.API.Controller;

/// <summary>
/// The base of the controllers under /1/accounts: the route prefix, the API token and the
/// ApiController behaviour, which subclasses inherit. [Tags] and [ApiVersion] are not inherited
/// (both attributes say Inherited = false), so each controller still names them.
/// </summary>
[ApiController]
[Route("/{version:apiVersion}/accounts")]
[Authorize(AuthenticationSchemes = VrcxAuthSchemes.ApiToken)]
public abstract class AccountControllerBase : VrcxControllerBase;
