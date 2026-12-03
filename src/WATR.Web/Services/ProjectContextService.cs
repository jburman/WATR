using WATR.Shared.DTOs;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;

namespace WATR.Web.Services;

public class ProjectContextService
{
    private readonly ProtectedLocalStorage _localStorage;

    public ProjectContextService(ProtectedLocalStorage localStorage)
    {
        _localStorage = localStorage;
    }

    public ProjectDto? SelectedProject { get; private set; }
    
    public event Action? OnProjectChanged;

    public async Task SelectProjectAsync(ProjectDto? project, Guid? organizationId = null)
    {
        SelectedProject = project;
        OnProjectChanged?.Invoke();

        var storageKey = GetStorageKey(organizationId ?? project?.OrganizationId);

        if (project != null)
        {
            try
            {
                await _localStorage.SetAsync(storageKey, project.Id);
            }
            catch
            {
                // Ignore storage errors (e.g. prerendering)
            }
        }
        else
        {
            try
            {
                await _localStorage.DeleteAsync(storageKey);
            }
            catch
            {
                // Ignore
            }
        }
    }

    // Keep synchronous for backward compatibility if needed, but prefer Async
    public void SelectProject(ProjectDto? project)
    {
        _ = SelectProjectAsync(project); // Fire and forget storage update
    }

    public async Task<Guid?> GetStoredProjectIdAsync(Guid? organizationId = null)
    {
        try
        {
            var storageKey = GetStorageKey(organizationId);
            var result = await _localStorage.GetAsync<Guid>(storageKey);
            return result.Success ? result.Value : null;
        }
        catch
        {
            return null;
        }
    }

    private static string GetStorageKey(Guid? organizationId) =>
        organizationId.HasValue ? $"selectedProjectId_{organizationId.Value:N}" : "selectedProjectId";
}
