using System.ComponentModel.DataAnnotations;

namespace VRCX.API.Models.Requests;

public sealed class MemoRequest
{
    // Empty removes the memo, as it does on a world or an avatar.
    [Required(AllowEmptyStrings = true)]
    [StringLength(16384)]
    public required string Memo { get; set; }
}
