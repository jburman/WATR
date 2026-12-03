using System.ComponentModel.DataAnnotations;

namespace WATR.Shared.Models;

public class Organization
{
    public Guid Id { get; set; }

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public User? CreatedBy { get; set; }
    public ICollection<OrganizationMember> Members { get; set; } = new List<OrganizationMember>();
    public ICollection<OrganizationInvite> Invites { get; set; } = new List<OrganizationInvite>();
    public ICollection<Project> Projects { get; set; } = new List<Project>();
}
