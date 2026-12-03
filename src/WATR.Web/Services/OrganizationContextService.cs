using WATR.Shared.DTOs;

namespace WATR.Web.Services;

public class OrganizationContextService
{
    private readonly OrganizationService _organizationService;

    public OrganizationContextService(OrganizationService organizationService)
    {
        _organizationService = organizationService;
    }

    public List<OrganizationDto> UserOrganizations { get; private set; } = new();

    public OrganizationDto? SelectedOrganization { get; private set; }

    public bool IsInitialized { get; private set; }

    public event Action? OnOrganizationChanged;

    public async Task InitializeAsync(Guid userId)
    {
        if (IsInitialized) return;
        await RefreshAsync(userId);
        IsInitialized = true;
    }

    public async Task RefreshAsync(Guid userId, Guid? preferredOrgId = null)
    {
        UserOrganizations = await _organizationService.GetUserOrganizationsAsync(userId);

        if (UserOrganizations.Count == 0)
        {
            SelectedOrganization = null;
        }
        else
        {
            var targetId = preferredOrgId ?? await _organizationService.ResolveActiveOrganizationIdAsync(userId);
            SelectedOrganization = UserOrganizations.FirstOrDefault(o => o.Id == targetId)
                ?? UserOrganizations[0];
        }

        IsInitialized = true;
        OnOrganizationChanged?.Invoke();
    }

    public async Task SelectOrganizationAsync(Guid userId, Guid organizationId)
    {
        var target = UserOrganizations.FirstOrDefault(o => o.Id == organizationId);
        if (target == null)
        {
            UserOrganizations = await _organizationService.GetUserOrganizationsAsync(userId);
            target = UserOrganizations.FirstOrDefault(o => o.Id == organizationId);
        }

        if (target == null)
        {
            throw new UnauthorizedAccessException("User is not a member of the selected organization.");
        }

        await _organizationService.SetLastSelectedOrganizationAsync(userId, target.Id);
        SelectedOrganization = target;
        OnOrganizationChanged?.Invoke();
    }
}
