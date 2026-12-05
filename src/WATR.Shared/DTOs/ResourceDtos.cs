using WATR.Shared.Enums;

namespace WATR.Shared.DTOs;

public class ProjectDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public Guid CreatedByUserId { get; set; }
    public Guid? OrganizationId { get; set; }
    public string? OrganizationName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public List<string> TaskTypes { get; set; } = new();

    public List<string> GetTaskSubTypes()
    {
        var subTypes = new List<string> { "Task" };
        if (TaskTypes != null)
        {
            subTypes.AddRange(TaskTypes.Where(t =>
                !string.IsNullOrWhiteSpace(t) &&
                !string.Equals(t.Trim(), "Decision", StringComparison.OrdinalIgnoreCase)));
        }
        return subTypes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

public class CreateProjectRequest
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> TaskTypes { get; set; } = new();
}

public class UpdateProjectRequest
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> TaskTypes { get; set; } = new();
}

public class TaskItemDto
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public int TaskNumber { get; set; }
    public string? TaskHandle { get; set; }
    public string? TaskType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public TaskItemStatus Status { get; set; }
    public TaskPriority Priority { get; set; }
    public Guid? AssignedToUserId { get; set; }
    public string? AssignedToName { get; set; }
    public string? AssignedToDisplayName { get; set; }
    public Guid CreatedByUserId { get; set; }
    public string CreatedByDisplayName { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public List<string> Tags { get; set; } = new();
    public string? SupersededByHandle { get; set; }
    public List<string> SupersedesHandles { get; set; } = new();
    public List<TaskNoteDto> Notes { get; set; } = new();
}

public class TaskItemSummaryDto
{
    public Guid Id { get; set; }
    public int TaskNumber { get; set; }
    public string? TaskHandle { get; set; }
    public string? TaskType { get; set; }
    public string Title { get; set; } = string.Empty;
    public TaskItemStatus Status { get; set; }
    public TaskPriority Priority { get; set; }
    public string? AssignedToDisplayName { get; set; }
    public DateTime UpdatedAt { get; set; }
    public List<string> Tags { get; set; } = new();
    public string? SupersededByHandle { get; set; }
    public List<string> SupersedesHandles { get; set; } = new();
}

public class CreateTaskRequest
{
    public string Title { get; set; } = string.Empty;
    public string TaskHandle { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string? TaskType { get; set; }
    public TaskPriority Priority { get; set; } = TaskPriority.None;
    public TaskItemStatus? Status { get; set; }
    public List<string>? Tags { get; set; }
    public string? SupersededByHandle { get; set; }
    public List<string>? SupersedesHandles { get; set; }
}

public class UpdateTaskRequest
{
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string? TaskHandle { get; set; }
    public string? TaskType { get; set; }
    public TaskItemStatus Status { get; set; }
    public TaskPriority Priority { get; set; }
    public Guid? AssignedToUserId { get; set; }
    public string? AssignedToName { get; set; }
    public List<string>? Tags { get; set; }
    public string? SupersededByHandle { get; set; }
    public List<string>? SupersedesHandles { get; set; }
}

public class ProjectMemberDto
{
    public Guid UserId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public ProjectRole Role { get; set; }
}

public class PatchTaskRequest
{
    public string? Title { get; set; }
    public string? Body { get; set; }
    public string? TaskHandle { get; set; }
    public string? TaskType { get; set; }
    public TaskItemStatus? Status { get; set; }
    public TaskPriority? Priority { get; set; }
    public Guid? AssignedToUserId { get; set; }
    public string? AssignedToName { get; set; }
    public List<string>? Tags { get; set; }
    public string? SupersededByHandle { get; set; }
    public List<string>? SupersedesHandles { get; set; }
}

public class ObsoleteDecisionRequest
{
    public string? SupersededByHandle { get; set; }
}

public class TaskNoteDto
{
    public Guid Id { get; set; }
    public string AuthorDisplayName { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public class CreateTaskNoteRequest
{
    public string Content { get; set; } = string.Empty;
}

public class UserDto
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public class TaskSearchResultDto
{
    public TaskItemSummaryDto Task { get; set; } = new();
    public float SimilarityScore { get; set; }
    public string? MatchedPreview { get; set; }
}

public class WatrStatusDto
{
    public string ServerUrl { get; set; } = string.Empty;
    public string UserDisplayName { get; set; } = string.Empty;
    public string UserEmail { get; set; } = string.Empty;
    public string? LocalProject { get; set; }
    public string? DefaultProject { get; set; }
    public string? ActiveProject { get; set; }
    public string? ActiveOrganization { get; set; }
    public Guid? ActiveOrganizationId { get; set; }
}

public class OrganizationDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public OrganizationRole Role { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public int MemberCount { get; set; }
}

public class CreateOrganizationRequest
{
    public string Name { get; set; } = string.Empty;
}

public class SelectOrganizationRequest
{
    public Guid? OrganizationId { get; set; }
}

public class OrganizationMemberDto
{
    public Guid UserId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public OrganizationRole Role { get; set; }
    public DateTime JoinedAt { get; set; }
}

public class CreateOrganizationInviteRequest
{
    public int ExpiresInDays { get; set; } = 7;
    public int? MaxUses { get; set; }
}

public class OrganizationInviteDto
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public string OrganizationName { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string CreatedByDisplayName { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public int? MaxUses { get; set; }
    public int UseCount { get; set; }
    public bool IsActive { get; set; }
}

public class InvitePreviewDto
{
    public Guid OrganizationId { get; set; }
    public string OrganizationName { get; set; } = string.Empty;
    public bool IsValid { get; set; }
    public string? InvalidReason { get; set; }
    public bool IsAlreadyMember { get; set; }
}


