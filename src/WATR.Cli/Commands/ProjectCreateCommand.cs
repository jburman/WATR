using Spectre.Console;
using Spectre.Console.Cli;
using WATR.Cli.Services;
using WATR.Shared.DTOs;

namespace WATR.Cli.Commands;

public class ProjectCreateCommand : AsyncCommand<ProjectCreateCommand.Settings>
{
    private readonly ApiClient _api;
    private readonly ProjectContextHelper _projectContext;

    public ProjectCreateCommand(ApiClient api, ProjectContextHelper projectContext)
    {
        _api = api;
        _projectContext = projectContext;
    }

    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; set; } = string.Empty;

        [CommandOption("-d|--description <TEXT>")]
        public string Description { get; set; } = string.Empty;

        [CommandOption("--task-types <TYPES>")]
        public string? TaskTypes { get; set; }

        [CommandOption("-o|--org <ORG>")]
        public string? Organization { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        try
        {
            var request = new CreateProjectRequest
            {
                Name = settings.Name,
                Description = settings.Description,
                TaskTypes = string.IsNullOrWhiteSpace(settings.TaskTypes)
                    ? new List<string>()
                    : settings.TaskTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            };

            var path = "api/v1/projects";
            if (!string.IsNullOrWhiteSpace(settings.Organization))
            {
                var org = await _projectContext.ResolveOrganizationAsync(settings.Organization);
                path += $"?organizationId={org.Id}";
            }

            var project = await _api.PostAsync<ProjectDto>(path, request);

            var orgNote = string.IsNullOrWhiteSpace(project.OrganizationName) ? string.Empty : $", org: {project.OrganizationName}";
            AnsiConsole.MarkupLine($"[green]✅ Created project '{project.Name}' (ID: {project.Id}{orgNote})[/]");
            return 0;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error: {ex.Message}[/]");
            return 1;
        }
    }
}
