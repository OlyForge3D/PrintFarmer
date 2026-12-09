using System.ComponentModel.DataAnnotations;

namespace Farm.Infrastructure.Domain;

/// <summary>
/// Records that a page tour has been presented to an account (issue #4016).
/// </summary>
/// <remarks>
/// The row is an atomic claim created before a tour opens, so it means "presented",
/// not "completed": an interrupted tour still counts. It intentionally stores no
/// timestamp or progress and is cascade-deleted with the user.
/// </remarks>
public class UserPageTourView
{
    public Guid UserId { get; set; }

    public User User { get; set; } = null!;

    [MaxLength(64)]
    public string TourId { get; set; } = string.Empty;
}
