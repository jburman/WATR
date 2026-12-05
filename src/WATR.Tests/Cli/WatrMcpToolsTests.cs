using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Server;
using WATR.Cli.Mcp;
using WATR.Cli.Services;
using WATR.Shared.DTOs;
using Xunit;

namespace WATR.Tests.Cli;

public class WatrMcpToolsTests
{
    [Fact]
    public void McpTools_ShouldHaveMcpServerToolTypeAttribute()
    {
        var attr = typeof(WatrMcpTools).GetCustomAttribute<McpServerToolTypeAttribute>();
        Assert.NotNull(attr);
    }

    [Fact]
    public void McpTools_ShouldExposeAllThirteenToolsWithDescriptions()
    {
        string[] expectedToolNames =
        [
            "watr_status",
            "watr_list_organizations",
            "watr_list_projects",
            "watr_create_project",
            "watr_update_project",
            "watr_set_project",
            "watr_list_tasks",
            "watr_search_tasks",
            "watr_list_decisions",
            "watr_search_decisions",
            "watr_get_decision",
            "watr_get_task",
            "watr_create_task",
            "watr_record_decision",
            "watr_obsolete_decision",
            "watr_update_decision",
            "watr_update_task",
            "watr_claim_task",
            "watr_release_task",
            "watr_complete_task",
            "watr_add_note"
        ];

        var methods = typeof(WatrMcpTools).GetMethods(BindingFlags.Public | BindingFlags.Instance);
        var tools = new Dictionary<string, (MethodInfo Method, McpServerToolAttribute ToolAttr, string Description)>();

        foreach (var method in methods)
        {
            var toolAttr = method.GetCustomAttribute<McpServerToolAttribute>();
            if (toolAttr != null)
            {
                var descAttr = method.GetCustomAttribute<DescriptionAttribute>();
                tools[toolAttr.Name ?? method.Name] = (method, toolAttr, descAttr?.Description ?? string.Empty);
            }
        }

        Assert.Equal(expectedToolNames.Length, tools.Count);

        foreach (var expectedName in expectedToolNames)
        {
            Assert.True(tools.ContainsKey(expectedName), $"Tool {expectedName} is missing from WatrMcpTools");
            var tool = tools[expectedName];
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), $"Tool {expectedName} lacks a Description");

            // Verify all method parameters have descriptions
            foreach (var param in tool.Method.GetParameters())
            {
                if (param.ParameterType == typeof(CancellationToken)) continue;
                var paramDesc = param.GetCustomAttribute<DescriptionAttribute>();
                Assert.True(paramDesc != null && !string.IsNullOrWhiteSpace(paramDesc.Description),
                    $"Parameter '{param.Name}' on tool '{expectedName}' is missing a [Description]");
            }
        }
    }

    [Fact]
    public async Task WatrStatus_UnconfiguredProject_ReturnsExpectedStatusDto()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "watr_status_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var configFile = Path.Combine(tempDir, "config.json");

        try
        {
            var config = new ConfigService(configFile);
            config.Save(new ConfigData { ServerUrl = "http://localhost:5000", DefaultProject = "MyProject" });

            // Using mock or dummy ApiClient with fake handler
            var mockHandler = new HttpMessageHandlerMock(req =>
            {
                if (req.RequestUri?.AbsolutePath.Contains("api/v1/user/me") == true)
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"id":"00000000-0000-0000-0000-000000000001","email":"test@watr.local","displayName":"Test Agent","createdAt":"2026-10-16T00:00:00Z"}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            });

            var httpClient = new HttpClient(mockHandler) { BaseAddress = new Uri("http://localhost:5000/") };
            var api = new ApiClient(config, new TokenStore(), httpClient);
            var projectContext = new ProjectContextHelper(config, api);
            var mcpTools = new WatrMcpTools(api, config, projectContext);

            var status = await mcpTools.GetStatusAsync();

            Assert.Equal("http://localhost:5000", status.ServerUrl);
            Assert.Equal("Test Agent", status.UserDisplayName);
            Assert.Equal("test@watr.local", status.UserEmail);
            Assert.Equal("MyProject", status.ActiveProject);
            Assert.Equal("MyProject", status.DefaultProject);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task DecisionTools_ShouldUseDecisionTaskTypeAndEndpoints()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "watr_decision_tools_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var configFile = Path.Combine(tempDir, "config.json");
        var projectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var decisionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var capturedRequests = new List<(HttpMethod Method, string PathAndQuery, string? Body)>();

        try
        {
            var config = new ConfigService(configFile);
            config.Save(new ConfigData { ServerUrl = "http://localhost:5000", DefaultProject = "MyProject" });

            var mockHandler = new HttpMessageHandlerMock(req =>
            {
                var pathAndQuery = req.RequestUri?.PathAndQuery ?? string.Empty;
                var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                capturedRequests.Add((req.Method, pathAndQuery, body));

                if (pathAndQuery == "/api/v1/projects")
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $$"""{"items":[{"id":"{{projectId}}","name":"MyProject","description":"","taskTypes":["Task","Decision"],"createdAt":"2026-10-16T00:00:00Z"}],"page":1,"pageSize":50,"totalCount":1}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                if (pathAndQuery.StartsWith($"/api/v1/projects/{projectId}/tasks/search", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $$"""[{"task":{"id":"{{decisionId}}","taskNumber":1,"taskHandle":"1-adr-sqlite","taskType":"Decision","title":"Use SQLite","status":2,"priority":2,"updatedAt":"2026-10-16T00:00:00Z","tags":["sqlite"],"supersedesHandles":[]},"similarityScore":0.92,"matchedPreview":"Use SQLite"}]""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                if (pathAndQuery.StartsWith($"/api/v1/projects/{projectId}/tasks/handle/", StringComparison.Ordinal) ||
                    pathAndQuery == $"/api/v1/tasks/{decisionId}")
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $$"""{"id":"{{decisionId}}","projectId":"{{projectId}}","taskNumber":1,"taskHandle":"1-adr-sqlite","taskType":"Decision","title":"Use SQLite","body":"Rationale","status":2,"priority":2,"createdAt":"2026-10-16T00:00:00Z","updatedAt":"2026-10-16T00:00:00Z","tags":["sqlite"],"supersedesHandles":[],"notes":[]}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                if (pathAndQuery.StartsWith($"/api/v1/projects/{projectId}/tasks", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $$"""{"items":[{"id":"{{decisionId}}","taskNumber":1,"taskHandle":"1-adr-sqlite","taskType":"Decision","title":"Use SQLite","status":2,"priority":2,"updatedAt":"2026-10-16T00:00:00Z","tags":["sqlite"],"supersedesHandles":[]}],"page":1,"pageSize":50,"totalCount":1}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            });

            var httpClient = new HttpClient(mockHandler) { BaseAddress = new Uri("http://localhost:5000/") };
            var api = new ApiClient(config, new TokenStore(), httpClient);
            var projectContext = new ProjectContextHelper(config, api);
            var mcpTools = new WatrMcpTools(api, config, projectContext);

            var listedDecisions = await mcpTools.ListDecisionsAsync(status: "Completed", tag: "sqlite");
            Assert.Single(listedDecisions);
            Assert.Contains(capturedRequests, r => r.Method == HttpMethod.Get && r.PathAndQuery.Contains("taskType=Decision") && r.PathAndQuery.Contains("status=Completed") && r.PathAndQuery.Contains("tag=sqlite"));

            var searchedDecisions = await mcpTools.SearchDecisionsAsync("why sqlite", status: "Completed", tag: "sqlite");
            Assert.Single(searchedDecisions);
            Assert.Contains(capturedRequests, r => r.Method == HttpMethod.Get && r.PathAndQuery.Contains("/tasks/search?") && r.PathAndQuery.Contains("taskType=Decision"));

            var fetchedDecision = await mcpTools.GetDecisionAsync("1-adr-sqlite");
            Assert.Equal(decisionId, fetchedDecision.Id);

            var updatedDecision = await mcpTools.UpdateDecisionAsync("1-adr-sqlite", title: "Use SQLite Vectors", body: "Updated rationale", tags: "sqlite,vector");
            Assert.Equal(decisionId, updatedDecision.Id);
            Assert.Contains(capturedRequests, r => r.Method == HttpMethod.Patch && r.PathAndQuery == $"/api/v1/tasks/{decisionId}" && r.Body != null && r.Body.Contains("\"taskType\":\"Decision\""));

            await mcpTools.ListTasksAsync();
            Assert.Contains(capturedRequests, r => r.Method == HttpMethod.Get && r.PathAndQuery.Contains("taskType=%21Decision"));

            await mcpTools.SearchTasksAsync("find tasks");
            Assert.Contains(capturedRequests, r => r.Method == HttpMethod.Get && r.PathAndQuery.Contains("/tasks/search?") && r.PathAndQuery.Contains("taskType=%21Decision"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task SetProject_DisambiguatesDuplicateNamesAcrossOrganizations_AndPinsOrganizationInSettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "watr_org_disambig_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var configFile = Path.Combine(tempDir, "config.json");
        var orgAlphaId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var orgBetaId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var projAlphaId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var projBetaId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var capturedPaths = new List<string>();

        try
        {
            var config = new ConfigService(configFile, tempDir);
            config.Save(new ConfigData { ServerUrl = "http://localhost:5000" });

            var mockHandler = new HttpMessageHandlerMock(req =>
            {
                var pathAndQuery = req.RequestUri?.PathAndQuery ?? string.Empty;
                capturedPaths.Add(pathAndQuery);

                if (pathAndQuery == "/api/v1/organizations")
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $$"""[{"id":"{{orgAlphaId}}","name":"Org Alpha","role":1,"createdByUserId":"00000000-0000-0000-0000-000000000001","createdAt":"2026-10-16T00:00:00Z","memberCount":2},{"id":"{{orgBetaId}}","name":"Org Beta","role":0,"createdByUserId":"00000000-0000-0000-0000-000000000002","createdAt":"2026-10-16T00:00:00Z","memberCount":3}]""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                if (pathAndQuery.Contains("allOrganizations=true"))
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $$"""{"items":[{"id":"{{projAlphaId}}","name":"API","description":"","organizationId":"{{orgAlphaId}}","organizationName":"Org Alpha","taskTypes":["Task","Decision"],"createdAt":"2026-10-16T00:00:00Z"},{"id":"{{projBetaId}}","name":"API","description":"","organizationId":"{{orgBetaId}}","organizationName":"Org Beta","taskTypes":["Task","Decision"],"createdAt":"2026-10-16T00:00:00Z"}],"page":1,"pageSize":100,"totalCount":2}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                if (pathAndQuery.Contains($"organizationId={orgBetaId}"))
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $$"""{"items":[{"id":"{{projBetaId}}","name":"API","description":"","organizationId":"{{orgBetaId}}","organizationName":"Org Beta","taskTypes":["Task","Decision"],"createdAt":"2026-10-16T00:00:00Z"}],"page":1,"pageSize":100,"totalCount":1}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                if (pathAndQuery.StartsWith($"/api/v1/projects/{projBetaId}/tasks", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"items":[],"page":1,"pageSize":50,"totalCount":0}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            });

            var httpClient = new HttpClient(mockHandler) { BaseAddress = new Uri("http://localhost:5000/") };
            var api = new ApiClient(config, new TokenStore(Path.Combine(tempDir, "tokens.dat")), httpClient);
            var projectContext = new ProjectContextHelper(config, api);
            var mcpTools = new WatrMcpTools(api, config, projectContext);

            // List organizations works
            var orgs = await mcpTools.ListOrganizationsAsync();
            Assert.Equal(2, orgs.Count);

            // Setting ambiguous project without org throws clear disambiguation error
            var ex = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => mcpTools.SetProjectAsync("API"));
            Assert.Contains("Org Alpha", ex.Message);
            Assert.Contains("Org Beta", ex.Message);

            // Specifying organization succeeds and saves org ID/name to .watr/settings.json
            var result = await mcpTools.SetProjectAsync("API", organization: "Org Beta");
            Assert.Contains("Org Beta", result);

            var saved = config.GetLocalSettings();
            Assert.NotNull(saved);
            Assert.Equal("API", saved!.ProjectName);
            Assert.Equal(orgBetaId, saved.OrganizationId);
            Assert.Equal("Org Beta", saved.OrganizationName);

            // Subsequent task calls automatically scope to Org Beta's project
            await mcpTools.ListTasksAsync();
            Assert.Contains(capturedPaths, p => p.StartsWith($"/api/v1/projects/{projBetaId}/tasks", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    private class HttpMessageHandlerMock : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public HttpMessageHandlerMock(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }
}
