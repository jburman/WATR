using Spectre.Console;
using Spectre.Console.Cli;
using WATR.Cli.Services;
using WATR.Shared.DTOs;

namespace WATR.Cli.Commands;

public class ProjectSetCommand : AsyncCommand<ProjectSetCommand.Settings>
{
    private readonly ProjectContextHelper _projectContext;

    public ProjectSetCommand(ProjectContextHelper projectContext)
    {
        _projectContext = projectContext;
    }

    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; set; } = string.Empty;

        [CommandOption("-o|--org <ORG>")]
        public string? Organization { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        try
        {
            var project = await _projectContext.ResolveProjectDtoAsync(
                settings.Name,
                settings.Organization,
                searchAllOrgsIfUnspecified: string.IsNullOrWhiteSpace(settings.Organization),
                cancellationToken: cancellationToken);

            _projectContext.SaveWorkspaceProject(project);

            var orgNote = string.IsNullOrWhiteSpace(project.OrganizationName) ? string.Empty : $" (org: {project.OrganizationName})";
            AnsiConsole.MarkupLine($"[green]✅ Linked current directory to project: {project.Name}{orgNote}[/]");
            return 0;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error: {ex.Message}[/]");
            return 3;
        }
    }
}
