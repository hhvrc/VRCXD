using System.Net;
using VRCX.Common.Problems;

namespace VRCX.Common.Errors;

/// <summary>Why a spoken command from a PC was not carried out.</summary>
public static class VoiceError
{
    public static VrcxProblem ProfileChanged => new("Voice.ProfileChanged", "The voice profile changed on another PC. Reopen it before saving.", HttpStatusCode.Conflict);
    public static VrcxProblem NoContext => new("Voice.NoContext", "That PC is not running exactly one VRChat client that is signed in and in an instance", HttpStatusCode.Conflict);
    public static VrcxProblem StaleSession => new("Voice.StaleSession", "The account, the game or the instance changed since the command was spoken", HttpStatusCode.Conflict);
    public static VrcxProblem NoControls => new("Voice.NoControls", "No PC reports the avatar controls of this account's running game", HttpStatusCode.Conflict);
    public static VrcxProblem AvatarChanged => new("Voice.AvatarChanged", "Another avatar is worn now", HttpStatusCode.Conflict);
    public static VrcxProblem ControlsBusy => new("Voice.ControlsBusy", "The game or avatar just changed, or too many changes wait for the PC", HttpStatusCode.Conflict);
    public static VrcxProblem DuplicateCommand => new("Voice.DuplicateCommand", "This command was already received", HttpStatusCode.Conflict);
    public static VrcxProblem UnknownAction => new("Voice.UnknownAction", "The action must be wear, whoJoined, dndOn or dndOff", HttpStatusCode.BadRequest);
    public static VrcxProblem InvalidCommand(string detail) => new("Voice.InvalidCommand", "The command is not valid", HttpStatusCode.BadRequest, detail);
    public static VrcxProblem AvatarRestricted => new("Voice.AvatarRestricted", "Only the safe avatar may be worn in an instance that is not age gated", HttpStatusCode.Forbidden);
}
