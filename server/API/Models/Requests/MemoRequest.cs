using System.ComponentModel.DataAnnotations;
using VRCX.Common.Features.Memos;

namespace VRCX.API.Models.Requests;

public sealed class MemoRequest
{
    // Empty removes the memo, as it does on a world or an avatar.
    [Required(AllowEmptyStrings = true)]
    [StringLength(MemoStore.MaxUserMemoLength)]
    public required string Memo { get; set; }
}
