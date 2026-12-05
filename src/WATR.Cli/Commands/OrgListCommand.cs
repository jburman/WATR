using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Cli;
using WATR.Cli.Services;
using WATR.Shared.DTOs;
using WATR.Shared.Json;

namespace WATR.Cli.Commands;

public class OrgListCommand : AsyncCommand<OrgListCommand.Settings>
{
    private readonly ApiClient _api;

    public OrgListCommand(ApiClient api)
    {
        _api = api;
    }

    public class Settings : CommandSettings
    {
        [CommandOption("--json")]
        public bool Json { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        try
        {
            var orgs = await _api.GetAsync<List<OrganizationDto>>("api/v1/organizations");

            if (settings.Json)
            {
                var json = JsonSerializer.Serialize(orgs, AppJsonContext.Default.ListOrganizationDto);
                AnsiConsole.Write(new Text(json));
                return 0;
            }

            if (orgs.Count == 0)
            {
                AnsiConsole.MarkupLine("[yellow]You are not currently a member of any organization (personal workspace).[/]");
                return 0;
            }

            var table = new Table();
            table.AddColumn("ID");
            table.AddColumn("Name");
            table.AddColumn("Role");
            table.AddColumn("Members");
            table.AddColumn("Created");

            foreach (var org in orgs)
            {
                table.AddRow(
                    org.Id.ToString()[..8],
                    org.Name,
                    org.Role.ToString(),
                    org.MemberCount.ToString(),
                    org.CreatedAt.ToLocalTime().ToString("d")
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
