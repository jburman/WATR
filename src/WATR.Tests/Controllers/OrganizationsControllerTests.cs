using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WATR.Shared.DTOs;
using WATR.Shared.Enums;
using WATR.Shared.Models;
using WATR.Tests.Helpers;
using WATR.Web.Data;
using WATR.Web.Services;
using Xunit;

namespace WATR.Tests.Controllers;

public class OrganizationsControllerTests : ControllerTestBase
{
    public OrganizationsControllerTests(CustomWebApplicationFactory factory) : base(factory)
    {
    }

    private async Task<(User User, HttpClient Client)> CreateAuthenticatedClientAsync(string displayName)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = $"user-{Guid.NewGuid()}@example.com",
            DisplayName = displayName,
            CreatedAt = DateTime.UtcNow
        };

        using (var scope = _factory.Services.CreateScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<WatrDbContext>>();
            using var db = await dbFactory.CreateDbContextAsync();
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        var client = _factory.CreateClient();
        var token = AuthHelper.GenerateJwtToken(user.Id, user.Email, _testKey);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (user, client);
    }

    [Fact]
    public async Task PersonalUsers_OnlySeeOwnProjectsAndUsers_AndCanReuseProjectNames()
    {
        var (userA, clientA) = await CreateAuthenticatedClientAsync("Alice");
        var (userB, clientB) = await CreateAuthenticatedClientAsync("Bob");
        using var _ = clientA;
        using var __ = clientB;

        var createAResp = await clientA.PostAsJsonAsync("api/v1/projects", new CreateProjectRequest
        {
            Name = "Shared Name",
            Description = "Alice's personal project"
        });
        Assert.Equal(HttpStatusCode.Created, createAResp.StatusCode);
        var projectA = await createAResp.Content.ReadFromJsonAsync<ProjectDto>();
        Assert.NotNull(projectA);
        Assert.Null(projectA!.OrganizationId);

        // Bob has no org and should not see Alice's project
        var bobProjects = await clientB.GetFromJsonAsync<PaginatedResponse<ProjectDto>>("api/v1/projects");
        Assert.NotNull(bobProjects);
        Assert.Empty(bobProjects!.Items);

        // Bob cannot access Alice's project or its tasks
        var getProjectResp = await clientB.GetAsync($"api/v1/projects/{projectA.Id}");
        Assert.Equal(HttpStatusCode.NotFound, getProjectResp.StatusCode);

        var getTasksResp = await clientB.GetAsync($"api/v1/projects/{projectA.Id}/tasks");
        Assert.Equal(HttpStatusCode.Forbidden, getTasksResp.StatusCode);

        // Bob can create his own personal project with the exact same name
        var createBResp = await clientB.PostAsJsonAsync("api/v1/projects", new CreateProjectRequest
        {
            Name = "Shared Name",
            Description = "Bob's personal project"
        });
        Assert.Equal(HttpStatusCode.Created, createBResp.StatusCode);

        // Visible users for a personal user only includes themselves
        using var scope = _factory.Services.CreateScope();
        var userService = scope.ServiceProvider.GetRequiredService<UserService>();
        var visibleToBob = await userService.GetVisibleUsersAsync(userB.Id, null);
        Assert.Single(visibleToBob);
        Assert.Equal(userB.Id, visibleToBob[0].Id);
    }

    [Fact]
    public async Task CreateOrganization_ReassignsCreatorPersonalProjects_AndKeepsOtherUsersIsolated()
    {
        var (userA, clientA) = await CreateAuthenticatedClientAsync("Alice");
        var (userB, clientB) = await CreateAuthenticatedClientAsync("Bob");
        using var _ = clientA;
        using var __ = clientB;

        // Alice creates two personal projects and a task
        var p1Resp = await clientA.PostAsJsonAsync("api/v1/projects", new CreateProjectRequest { Name = "Alpha", Description = "A1" });
        var p2Resp = await clientA.PostAsJsonAsync("api/v1/projects", new CreateProjectRequest { Name = "Beta", Description = "A2" });
        var p1 = (await p1Resp.Content.ReadFromJsonAsync<ProjectDto>())!;
        var p2 = (await p2Resp.Content.ReadFromJsonAsync<ProjectDto>())!;

        var taskResp = await clientA.PostAsJsonAsync($"api/v1/projects/{p1.Id}/tasks", new CreateTaskRequest
        {
            Title = "Initial task",
            TaskHandle = "init-task",
            Body = "Created before org"
        });
        taskResp.EnsureSuccessStatusCode();

        // Bob also creates a personal project
        var bobProjResp = await clientB.PostAsJsonAsync("api/v1/projects", new CreateProjectRequest { Name = "Bob Private", Description = "Private" });
        var bobProj = (await bobProjResp.Content.ReadFromJsonAsync<ProjectDto>())!;

        // Alice creates an Organization
        var createOrgResp = await clientA.PostAsJsonAsync("api/v1/organizations", new CreateOrganizationRequest { Name = "Acme Corp" });
        Assert.Equal(HttpStatusCode.Created, createOrgResp.StatusCode);
        var org = (await createOrgResp.Content.ReadFromJsonAsync<OrganizationDto>())!;
        Assert.Equal("Acme Corp", org.Name);
        Assert.Equal(OrganizationRole.Admin, org.Role);

        // Verify Alice's projects were reassigned to Acme Corp and Bob's remained personal
        var aliceProjects = await clientA.GetFromJsonAsync<PaginatedResponse<ProjectDto>>("api/v1/projects");
        Assert.NotNull(aliceProjects);
        Assert.Equal(2, aliceProjects!.Items.Count);
        Assert.All(aliceProjects.Items, p => Assert.Equal(org.Id, p.OrganizationId));

        using (var scope = _factory.Services.CreateScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<WatrDbContext>>();
            using var db = await dbFactory.CreateDbContextAsync();
            var reloadedBobProj = await db.Projects.FindAsync(bobProj.Id);
            Assert.Null(reloadedBobProj!.OrganizationId);
        }
    }

    [Fact]
    public async Task OrganizationInvites_AllowJoiningAndSharing_EnforceAdminAndRevocationAndMaxUses()
    {
        var (alice, clientA) = await CreateAuthenticatedClientAsync("Alice");
        var (bob, clientB) = await CreateAuthenticatedClientAsync("Bob");
        var (charlie, clientC) = await CreateAuthenticatedClientAsync("Charlie");
        using var _ = clientA;
        using var __ = clientB;
        using var ___ = clientC;

        // Alice creates project & org
        var pResp = await clientA.PostAsJsonAsync("api/v1/projects", new CreateProjectRequest { Name = "Core Platform", Description = "Main" });
        var project = (await pResp.Content.ReadFromJsonAsync<ProjectDto>())!;

        var orgResp = await clientA.PostAsJsonAsync("api/v1/organizations", new CreateOrganizationRequest { Name = "Foundry" });
        var org = (await orgResp.Content.ReadFromJsonAsync<OrganizationDto>())!;

        // Bob cannot view members, create invites, or select Foundry without an invite
        Assert.Equal(HttpStatusCode.Forbidden, (await clientB.GetAsync($"api/v1/organizations/{org.Id}/members")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientB.PostAsJsonAsync($"api/v1/organizations/{org.Id}/invites", new CreateOrganizationInviteRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientB.PostAsJsonAsync("api/v1/organizations/select", new SelectOrganizationRequest { OrganizationId = org.Id })).StatusCode);

        // Alice creates a single-use invite link
        var inviteResp = await clientA.PostAsJsonAsync($"api/v1/organizations/{org.Id}/invites", new CreateOrganizationInviteRequest
        {
            ExpiresInDays = 7,
            MaxUses = 1
        });
        Assert.Equal(HttpStatusCode.OK, inviteResp.StatusCode);
        var invite = (await inviteResp.Content.ReadFromJsonAsync<OrganizationInviteDto>())!;

        // Anonymous preview shows org name and valid status
        using var anonClient = _factory.CreateClient();
        var preview = await anonClient.GetFromJsonAsync<InvitePreviewDto>($"api/v1/organizations/invites/{invite.Token}");
        Assert.NotNull(preview);
        Assert.True(preview!.IsValid);
        Assert.Equal("Foundry", preview.OrganizationName);

        // Bob accepts the invite
        var acceptResp = await clientB.PostAsync($"api/v1/organizations/invites/{invite.Token}/accept", null);
        Assert.Equal(HttpStatusCode.OK, acceptResp.StatusCode);
        var joinedOrg = (await acceptResp.Content.ReadFromJsonAsync<OrganizationDto>())!;
        Assert.Equal(org.Id, joinedOrg.Id);
        Assert.Equal(OrganizationRole.Member, joinedOrg.Role);

        // Bob now sees Foundry's projects, tasks, and members
        var bobProjects = await clientB.GetFromJsonAsync<PaginatedResponse<ProjectDto>>("api/v1/projects");
        Assert.Single(bobProjects!.Items);
        Assert.Equal(project.Id, bobProjects.Items[0].Id);

        var bobCreateTask = await clientB.PostAsJsonAsync($"api/v1/projects/{project.Id}/tasks", new CreateTaskRequest
        {
            Title = "Bob's task",
            TaskHandle = "bob-task",
            Body = "Joined via invite"
        });
        Assert.Equal(HttpStatusCode.Created, bobCreateTask.StatusCode);

        var members = await clientB.GetFromJsonAsync<List<OrganizationMemberDto>>($"api/v1/organizations/{org.Id}/members");
        Assert.Equal(2, members!.Count);
        Assert.Contains(members, m => m.UserId == alice.Id && m.Role == OrganizationRole.Admin);
        Assert.Contains(members, m => m.UserId == bob.Id && m.Role == OrganizationRole.Member);

        // Non-admin member Bob cannot create new invites
        Assert.Equal(HttpStatusCode.Forbidden, (await clientB.PostAsJsonAsync($"api/v1/organizations/{org.Id}/invites", new CreateOrganizationInviteRequest())).StatusCode);

        // Single-use invite is now exhausted — Charlie cannot use it
        var charlieAccept = await clientC.PostAsync($"api/v1/organizations/invites/{invite.Token}/accept", null);
        Assert.Equal(HttpStatusCode.BadRequest, charlieAccept.StatusCode);

        // Alice creates another invite and revokes it — Charlie cannot use it either
        var invite2Resp = await clientA.PostAsJsonAsync($"api/v1/organizations/{org.Id}/invites", new CreateOrganizationInviteRequest { ExpiresInDays = 7 });
        var invite2 = (await invite2Resp.Content.ReadFromJsonAsync<OrganizationInviteDto>())!;
        Assert.Equal(HttpStatusCode.NoContent, (await clientA.DeleteAsync($"api/v1/organizations/{org.Id}/invites/{invite2.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await clientC.PostAsync($"api/v1/organizations/invites/{invite2.Token}/accept", null)).StatusCode);
    }

    [Fact]
    public async Task MultipleOrganizations_SwitchingPersistsLastSelectedAndIsolatesProjects()
    {
        var (alice, clientA) = await CreateAuthenticatedClientAsync("Alice");
        using var _ = clientA;

        // Create Org One and a project in it
        var org1 = (await (await clientA.PostAsJsonAsync("api/v1/organizations", new CreateOrganizationRequest { Name = "Org One" }))
            .Content.ReadFromJsonAsync<OrganizationDto>())!;
        var proj1 = (await (await clientA.PostAsJsonAsync("api/v1/projects", new CreateProjectRequest { Name = "One Project", Description = "In Org 1" }))
            .Content.ReadFromJsonAsync<ProjectDto>())!;
        Assert.Equal(org1.Id, proj1.OrganizationId);

        // Create Org Two and a project in it
        var org2 = (await (await clientA.PostAsJsonAsync("api/v1/organizations", new CreateOrganizationRequest { Name = "Org Two" }))
            .Content.ReadFromJsonAsync<OrganizationDto>())!;
        var proj2 = (await (await clientA.PostAsJsonAsync("api/v1/projects", new CreateProjectRequest { Name = "Two Project", Description = "In Org 2" }))
            .Content.ReadFromJsonAsync<ProjectDto>())!;
        Assert.Equal(org2.Id, proj2.OrganizationId);

        // Active org is Org Two -> only sees Two Project
        var org2Projects = await clientA.GetFromJsonAsync<PaginatedResponse<ProjectDto>>("api/v1/projects");
        Assert.Single(org2Projects!.Items);
        Assert.Equal(proj2.Id, org2Projects.Items[0].Id);

        // Switch back to Org One -> remembers choice and only sees One Project
        var selectResp = await clientA.PostAsJsonAsync("api/v1/organizations/select", new SelectOrganizationRequest { OrganizationId = org1.Id });
        Assert.Equal(HttpStatusCode.NoContent, selectResp.StatusCode);

        var org1Projects = await clientA.GetFromJsonAsync<PaginatedResponse<ProjectDto>>("api/v1/projects");
        Assert.Single(org1Projects!.Items);
        Assert.Equal(proj1.Id, org1Projects.Items[0].Id);

        // A brand new OrganizationContextService (fresh session/reload) remembers Org One
        using var freshScope = _factory.Services.CreateScope();
        var orgContext = freshScope.ServiceProvider.GetRequiredService<OrganizationContextService>();
        await orgContext.InitializeAsync(alice.Id);
        Assert.Equal(2, orgContext.UserOrganizations.Count);
        Assert.Equal(org1.Id, orgContext.SelectedOrganization?.Id);
    }

    [Fact]
    public async Task ProjectNameUniqueness_DisallowsDuplicatesWithinOrg_AllowsSameNameAcrossOrgs_AndListsAllOrgs()
    {
        var (_, clientA) = await CreateAuthenticatedClientAsync("Alice");
        using var _ = clientA;

        var org1 = (await (await clientA.PostAsJsonAsync("api/v1/organizations", new CreateOrganizationRequest { Name = "Org Alpha" }))
            .Content.ReadFromJsonAsync<OrganizationDto>())!;
        var org2 = (await (await clientA.PostAsJsonAsync("api/v1/organizations", new CreateOrganizationRequest { Name = "Org Beta" }))
            .Content.ReadFromJsonAsync<OrganizationDto>())!;

        // Create "Backend" in Org Alpha
        var p1Resp = await clientA.PostAsJsonAsync($"api/v1/projects?organizationId={org1.Id}", new CreateProjectRequest { Name = "Backend" });
        Assert.Equal(HttpStatusCode.Created, p1Resp.StatusCode);
        var p1 = (await p1Resp.Content.ReadFromJsonAsync<ProjectDto>())!;
        Assert.Equal("Org Alpha", p1.OrganizationName);

        // Duplicate name (even different casing) in the same org is rejected
        var dupResp = await clientA.PostAsJsonAsync($"api/v1/projects?organizationId={org1.Id}", new CreateProjectRequest { Name = "backend" });
        Assert.Equal(HttpStatusCode.Conflict, dupResp.StatusCode);

        // Same project name in Org Beta succeeds
        var p2Resp = await clientA.PostAsJsonAsync($"api/v1/projects?organizationId={org2.Id}", new CreateProjectRequest { Name = "Backend" });
        Assert.Equal(HttpStatusCode.Created, p2Resp.StatusCode);
        var p2 = (await p2Resp.Content.ReadFromJsonAsync<ProjectDto>())!;
        Assert.Equal("Org Beta", p2.OrganizationName);

        // allOrganizations=true returns both with OrganizationName populated
        var allProjects = await clientA.GetFromJsonAsync<PaginatedResponse<ProjectDto>>("api/v1/projects?allOrganizations=true");
        Assert.NotNull(allProjects);
        Assert.Equal(2, allProjects!.Items.Count);
        Assert.Contains(allProjects.Items, p => p.Id == p1.Id && p.OrganizationName == "Org Alpha");
        Assert.Contains(allProjects.Items, p => p.Id == p2.Id && p.OrganizationName == "Org Beta");
    }
}
