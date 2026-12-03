using WATR.Shared.Enums;

namespace WATR.Shared.Models;

public class OrganizationMember
{
    public Guid OrganizationId { get; set; }

    public Guid UserId { get; set; }

    public OrganizationRole Role { get; set; } = OrganizationRole.Member;

    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;

    public Organization? Organization { get; set; }
    public User? User { get; set; }
}
