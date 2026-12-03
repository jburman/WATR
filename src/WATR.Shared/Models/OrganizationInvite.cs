using System.ComponentModel.DataAnnotations;

namespace WATR.Shared.Models;

public class OrganizationInvite
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    [Required]
    [MaxLength(64)]
    public string Token { get; set; } = string.Empty;

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAt { get; set; }

    public int? MaxUses { get; set; }

    public int UseCount { get; set; }

    public DateTime? RevokedAt { get; set; }

    public Organization? Organization { get; set; }
    public User? CreatedBy { get; set; }
}
