using Spectre.Console;
using Spectre.Console.Cli;
using WATR.Cli.Services;
using WATR.Shared.DTOs;

namespace WATR.Cli.Commands;

public class OrgSelectCommand : AsyncCommand<OrgSelectCommand.Settings>
{
    private readonly ApiClient _api;
    private readonly ProjectContextHelper _projectContext;

    public OrgSelectCommand(ApiClient api, ProjectContextHelper projectContext)
    {
        _api = api;
        _projectContext = projectContext;
    }

    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<ORGANIZATION>")]
        public string Organization { get; set; } = string.Empty;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        try
        {
            var org = await _projectContext.ResolveOrganizationAsync(settings.Organization);
            await _api.PostAsync("api/v1/organizations/select", new SelectOrganizationRequest { OrganizationId = org.Id });
            AnsiConsole.MarkupLine($"[green]✅ Active organization set to: {org.Name}[/]");
            return 0;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error: {ex.Message}[/]");
            return 1;
        }
    }
}
