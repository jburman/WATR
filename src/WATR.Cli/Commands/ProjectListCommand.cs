using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Cli;
using WATR.Cli.Services;
using WATR.Shared.DTOs;
using WATR.Shared.Json;

namespace WATR.Cli.Commands;

public class ProjectListCommand : AsyncCommand<ProjectListCommand.Settings>
{
    private readonly ApiClient _api;
    private readonly ProjectContextHelper _projectContext;

    public ProjectListCommand(ApiClient api, ProjectContextHelper projectContext)
    {
        _api = api;
        _projectContext = projectContext;
    }

    public class Settings : CommandSettings
    {
        [CommandOption("-o|--org <ORG>")]
        public string? Organization { get; set; }

        [CommandOption("--all-orgs")]
        public bool AllOrganizations { get; set; }

        [CommandOption("--json")]
        public bool Json { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        try
        {
            string path;
            if (!string.IsNullOrWhiteSpace(settings.Organization))
            {
                var org = await _projectContext.ResolveOrganizationAsync(settings.Organization);
                path = $"api/v1/projects?page=1&pageSize=100&organizationId={org.Id}";
            }
            else if (settings.AllOrganizations)
            {
                path = "api/v1/projects?page=1&pageSize=100&allOrganizations=true";
            }
            else
            {
                path = "api/v1/projects?page=1&pageSize=100";
            }

            var response = await _api.GetAsync<PaginatedResponse<ProjectDto>>(path);

            if (settings.Json)
            {
                var json = JsonSerializer.Serialize(response, AppJsonContext.Default.PaginatedResponseProjectDto);
                AnsiConsole.Write(new Text(json));
                return 0;
            }

            var table = new Table();
            table.AddColumn("ID");
            table.AddColumn("Name");
            table.AddColumn("Organization");
            table.AddColumn("Created");

            foreach (var project in response.Items)
            {
                table.AddRow(
                    project.Id.ToString()[..8],
                    project.Name,
                    project.OrganizationName ?? "[grey]Personal[/]",
                    project.CreatedAt.ToLocalTime().ToString("g")
                );
            }

            AnsiConsole.Write(table);
            return 0;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error: {ex.Message}[/]");
            return 1;
        }
    }
}
