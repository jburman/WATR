using System.ComponentModel.DataAnnotations;

namespace WATR.Shared.Models;

public class UserPassKey
{
    public Guid Id { get; set; }
    
    public Guid UserId { get; set; }
    
    [Required]
    public byte[] CredentialId { get; set; } = Array.Empty<byte>();
    
    [Required]
    public byte[] PublicKey { get; set; } = Array.Empty<byte>();
    
    public uint SignatureCounter { get; set; }
    
    public Guid AaGuid { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? LastUsedAt { get; set; }
    
    // Navigation property
    public User? User { get; set; }
}
