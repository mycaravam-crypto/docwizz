namespace DocWizz.Tests.Component;

// Scanner → CodeModel: C# snippets in, nodes and edges out.
public class CSharpScannerTests
{
    [Fact]
    public void Runtime_assembly_paths_ignore_empty_and_missing_entries()
    {
        var existing = typeof(object).Assembly.Location;
        var paths = string.Join(Path.PathSeparator, ["", existing, "", existing, Path.Combine(Path.GetTempPath(), "docwizz-missing-runtime.dll"), ""]);
        Assert.Equal([existing], CSharpScanner.ReferencePaths(paths));
        Assert.Empty(CSharpScanner.ReferencePaths(null));
        Assert.Empty(CSharpScanner.ReferencePaths(""));
    }

    // Regression: Windows supplies backslashes, while test-file filtering uses '/'-separated Git paths.
    [Theory]
    [InlineData(@"tests\Connector.Integration.Tests\FakeServiceNow.cs")]
    [InlineData("tests/Connector.Integration.Tests/FakeServiceNow.cs")]
    public void CSharp_source_paths_use_repository_separators(string path)
    {
        Assert.Equal("tests/Connector.Integration.Tests/FakeServiceNow.cs", CSharpScanner.NormalizeRelativePath(path));
    }

    [Fact]
    public void CSharp_scanner_normalizes_test_source_node_paths()
    {
        using var src = new Sources(("tests/Connector.Integration.Tests/FakeServiceNow.cs", """
            namespace Connector.Integration.Tests;
            public class FakeServiceNow { public void Reply() { } }
            """));
        var (nodes, _) = CSharpScanner.Scan(src.Root, src.Files);
        Assert.Contains(nodes, n => n.Id == "cs:Connector.Integration.Tests.FakeServiceNow"
            && n.File == "tests/Connector.Integration.Tests/FakeServiceNow.cs");
        Assert.All(nodes, n => Assert.DoesNotContain('\\', n.File));
    }

    static (Dictionary<string, Node> Nodes, HashSet<(string, string, string)> Edges) Scan(params (string, string)[] files)
    {
        using var src = new Sources(files);
        var (nodes, edges) = CSharpScanner.Scan(src.Root, src.Files);
        return (CodeModel.MergeHashes(nodes).DistinctBy(n => n.Id).ToDictionary(n => n.Id), edges.Select(e => (e.Kind, e.From, e.To)).ToHashSet());
    }

    [Fact]
    public void Constructor_injection_interface_dispatch_and_calls()
    {
        var (nodes, edges) = Scan(("Orders.cs", """
            namespace Shop;
            /// <summary>Places orders.</summary>
            public interface IOrders { void Place(int id); }
            public class Orders(IRepo repo) : IOrders { public void Place(int id) => repo.Save(id); }
            public interface IRepo { void Save(int id); }
            """));
        Assert.Contains(("injects", "cs:Shop.Orders", "cs:Shop.IRepo"), edges);
        Assert.Contains(("implements", "cs:Shop.Orders", "cs:Shop.IOrders"), edges);
        Assert.Contains(("calls", "cs:Shop.Orders.Place(int)", "cs:Shop.IRepo.Save(int)"), edges);
        Assert.Contains("<summary>Places orders.</summary>", nodes["cs:Shop.IOrders"].Doc);
    }

    // Regression: a record's compiler-generated copy constructor once showed up as the record injecting itself.
    [Fact]
    public void Record_copy_constructor_is_not_injection()
    {
        var (_, edges) = Scan(("Money.cs", "namespace Shop; public record Money(decimal Amount, string Currency);"));
        Assert.DoesNotContain(("injects", "cs:Shop.Money", "cs:Shop.Money"), edges);
    }

    // Regression: a partial class's hash must not depend on which file is read first.
    [Fact]
    public void Partial_class_hash_is_independent_of_file_order()
    {
        (string, string) a = ("A.cs", "namespace Shop; public partial class Report { public int Total() => 1; }");
        (string, string) b = ("B.cs", "namespace Shop; public partial class Report { int Extra() => 2; }");
        Assert.Equal(Scan(a, b).Nodes["cs:Shop.Report"].Hash, Scan(b, a).Nodes["cs:Shop.Report"].Hash);
    }

    // Regression: MapGroup prefixes and group-level RequireAuthorization reach the endpoints mapped on the group.
    [Fact]
    public void Minimal_api_group_prefix_and_authorization()
    {
        var (nodes, _) = Scan(("Program.cs", """
            var app = WebApplication.Create();
            var admin = app.MapGroup("/admin").RequireAuthorization();
            admin.MapDelete("/cache", () => Results.NoContent());
            app.MapGet("/health", () => "ok").AllowAnonymous();
            """));
        var delete = nodes["cs:endpoint:DELETE /admin/cache"];
        Assert.Contains("authorize", delete.Tags!);
        Assert.Contains("anonymous", nodes["cs:endpoint:GET /health"].Tags!);
    }

    // Regression (erp-connector): authorization through the project's own helpers that wrap RequireAuthorization.
    [Fact]
    public void Minimal_api_authorization_through_source_helpers()
    {
        var (nodes, _) = Scan(("Program.cs", """
            var app = WebApplication.Create();
            app.MapDelete("/users/{name}", (string name) => Results.NoContent()).RequirePermission("users.edit");
            var settings = app.MapGroup("/settings").RequireAdmin();
            settings.MapPut("/scheduler", () => Results.NoContent());
            app.MapPost("/login", () => Results.Ok()).Tagged();
            """), ("Auth.cs", """
            public static class AuthExtensions
            {
                public static TBuilder RequirePermission<TBuilder>(this TBuilder b, params string[] anyOf)
                    where TBuilder : IEndpointConventionBuilder => b.RequireAdmin();
                public static TBuilder RequireAdmin<TBuilder>(this TBuilder b)
                    where TBuilder : IEndpointConventionBuilder => b.RequireAuthorization("admin");
                public static TBuilder Tagged<TBuilder>(this TBuilder b)
                    where TBuilder : IEndpointConventionBuilder => b.WithTags("x");
            }
            """));
        Assert.Contains("authorize", nodes["cs:endpoint:DELETE /users/{name}"].Tags!);
        Assert.Contains("authorize", nodes["cs:endpoint:PUT /settings/scheduler"].Tags!);
        Assert.DoesNotContain("authorize", nodes["cs:endpoint:POST /login"].Tags!);
    }

    // Regression (erp-connector): a method-group handler declared in another file than its Map call crashed the scan
    // with "Syntax node is not within syntax tree" when its responses were read with the Map call's semantic model.
    [Fact]
    public void Minimal_api_method_group_handler_in_another_file()
    {
        var (nodes, edges) = Scan(("Program.cs", """
            var app = WebApplication.Create();
            app.MapPost("/drafts", Drafts.Create);
            """), ("Drafts.cs", """
            public record Draft(string Name);
            public static class Drafts
            {
                public static IResult Create(Draft draft) => Results.Created("/drafts/1", draft);
            }
            """));
        Assert.Contains(("calls", "cs:endpoint:POST /drafts", "cs:Drafts.Create(Draft)"), edges);
        Assert.Contains("201 Draft", nodes["cs:endpoint:POST /drafts"].Responses!);
    }

    [Fact]
    public void Controller_actions_are_endpoints_with_binding_sources()
    {
        var (nodes, _) = Scan(("OrdersController.cs", """
            using Microsoft.AspNetCore.Mvc;
            namespace Shop;
            [ApiController, Route("api/orders")]
            public class OrdersController : ControllerBase
            {
                [HttpGet("{id}")]
                public IActionResult Get(int id, [FromQuery] bool full) => Ok();
            }
            """));
        var get = nodes["cs:Shop.OrdersController.Get(int, bool)"];
        Assert.Equal(["endpoint", "GET"], get.Tags!.Take(2));
        Assert.Equal("api/orders/{id}", get.Route);
        Assert.Contains("controller", nodes["cs:Shop.OrdersController"].Tags!);
    }
}
