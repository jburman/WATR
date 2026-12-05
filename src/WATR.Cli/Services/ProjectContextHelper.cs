using Spectre.Console;
using WATR.Shared.DTOs;

namespace WATR.Cli.Services;

public class ProjectContextHelper
{
    private readonly ConfigService _config;
    private readonly ApiClient _api;

    public ProjectContextHelper(ConfigService config, ApiClient api)
    {
        _config = config;
        _api = api;
    }

    public string? ResolveProjectName(string? explicitProjectName)
    {
        if (!string.IsNullOrWhiteSpace(explicitProjectName))
        {
            return explicitProjectName;
        }

        var localSettings = _config.GetLocalSettings();
        if (localSettings != null && !string.IsNullOrWhiteSpace(localSettings.ProjectName))
        {
            return localSettings.ProjectName;
        }

        var globalConfig = _config.Load();
        if (!string.IsNullOrWhiteSpace(globalConfig.DefaultProject))
        {
            return globalConfig.DefaultProject;
        }

        return null;
    }

    public Task<string> ResolveProjectAsync(string? explicitProjectName, CancellationToken cancellationToken = default)
    {
        var projectName = ResolveProjectName(explicitProjectName);
        if (string.IsNullOrWhiteSpace(projectName))
        {
            throw new InvalidOperationException("No active project context found. Please specify the 'project' parameter or configure the active project using 'watr_set_project' or 'watr config set-project <name>'.");
        }

        return Task.FromResult(projectName);
    }

    public Task<List<OrganizationDto>> ListOrganizationsAsync() =>
        _api.GetAsync<List<OrganizationDto>>("api/v1/organizations");

    public async Task<OrganizationDto> ResolveOrganizationAsync(string organizationNameOrId)
    {
        var trimmed = organizationNameOrId.Trim();
        var orgs = await ListOrganizationsAsync();

        if (Guid.TryParse(trimmed, out var orgId))
        {
            var byId = orgs.FirstOrDefault(o => o.Id == orgId);
            if (byId != null) return byId;
            throw new InvalidOperationException($"Organization with ID '{trimmed}' was not found.");
        }

        var matches = orgs
            .Where(o => o.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 1)
        {
            return matches[0];
        }

        if (matches.Count > 1)
        {
            var ids = string.Join(", ", matches.Select(m => m.Id));
            throw new InvalidOperationException($"Multiple organizations named '{trimmed}' exist ({ids}). Please specify the organization ID.");
        }

        var available = orgs.Count > 0 ? $" Available organizations: {string.Join(", ", orgs.Select(o => o.Name))}." : string.Empty;
        throw new InvalidOperationException($"Organization '{trimmed}' was not found.{available}");
    }

    public async Task<ProjectDto> ResolveProjectDtoAsync(
        string? explicitProjectName,
        string? explicitOrganization = null,
        bool searchAllOrgsIfUnspecified = false,
        CancellationToken cancellationToken = default)
    {
        var projectName = await ResolveProjectAsync(explicitProjectName, cancellationToken);
        var localSettings = _config.GetLocalSettings();

        string path;
        string? scopedOrgLabel = null;
        if (!string.IsNullOrWhiteSpace(explicitOrganization))
        {
            var org = await ResolveOrganizationAsync(explicitOrganization);
            scopedOrgLabel = org.Name;
            path = $"api/v1/projects?page=1&pageSize=100&organizationId={org.Id}";
        }
        else if (string.IsNullOrWhiteSpace(explicitProjectName) && localSettings?.OrganizationId is Guid localOrgId)
        {
            scopedOrgLabel = localSettings.OrganizationName;
            path = $"api/v1/projects?page=1&pageSize=100&organizationId={localOrgId}";
        }
        else if (searchAllOrgsIfUnspecified)
        {
            path = "api/v1/projects?page=1&pageSize=100&allOrganizations=true";
        }
        else
        {
            path = "api/v1/projects";
        }

        var projects = await _api.GetAsync<PaginatedResponse<ProjectDto>>(path);
        var matches = projects.Items
            .Where(p => p.Name.Equals(projectName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            var orgDetail = string.IsNullOrWhiteSpace(scopedOrgLabel) ? string.Empty : $" in organization '{scopedOrgLabel}'";
            throw new InvalidOperationException($"Project '{projectName}' was not found{orgDetail}.");
        }

        if (matches.Count > 1)
        {
            var orgNames = matches
                .Select(p => string.IsNullOrWhiteSpace(p.OrganizationName) ? "Personal" : p.OrganizationName!)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            throw new InvalidOperationException(
                $"Project '{projectName}' exists in multiple organizations ({string.Join(", ", orgNames)}). Please specify the organization to disambiguate.");
        }

        return matches[0];
    }

    public void SaveWorkspaceProject(ProjectDto project)
    {
        var localSettings = _config.GetLocalSettings() ?? new LocalProjectSettings();
        localSettings.ProjectName = project.Name;
        localSettings.OrganizationId = project.OrganizationId;
        localSettings.OrganizationName = project.OrganizationName;
        _config.SaveLocalSettings(localSettings);
    }

    public async Task<string?> GetOrPromptProjectAsync(string? explicitProjectName, CancellationToken cancellationToken)
    {
        // 1. Explicit flag overrides all
        if (!string.IsNullOrEmpty(explicitProjectName))
        {
            return explicitProjectName;
        }

        // 2. Check local context
        var localSettings = _config.GetLocalSettings();
        if (localSettings != null && !string.IsNullOrEmpty(localSettings.ProjectName))
        {
            return localSettings.ProjectName;
        }

        // 3. Prompt user
        AnsiConsole.MarkupLine("[yellow]No project context found in this directory (looking for .watr/settings.json).[/]");
        var name = AnsiConsole.Ask<string>("Enter project name to link to this folder:");

        // 4. Validate
        try
        {
            var project = await ResolveProjectDtoAsync(name, explicitOrganization: null, searchAllOrgsIfUnspecified: true, cancellationToken: cancellationToken);
            SaveWorkspaceProject(project);
            
            AnsiConsole.MarkupLine($"[green]Linked directory to project: {project.Name}[/]");
            return project.Name;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error validating project: {ex.Message}[/]");
            return null;
        }
    }
}
