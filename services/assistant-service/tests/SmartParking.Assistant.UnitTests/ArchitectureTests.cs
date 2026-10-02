using NetArchTest.Rules;
using SmartParking.Assistant.Api.Endpoints;
using SmartParking.Assistant.Application.Assistant;
using SmartParking.Assistant.Domain.ValueObjects;
using SmartParking.Assistant.Infrastructure;

namespace SmartParking.Assistant.UnitTests;

/// <summary>
/// Dependency Rule của Clean Architecture: phụ thuộc chỉ trỏ VÀO TRONG (Api/Infrastructure → Application → Domain).
/// Tham chiếu giữa các project đã chặn phần lớn; các test này chặn nốt đường vòng qua NuGet package
/// (vd lỡ thêm HttpClient, MemoryCache hay ASP.NET Core vào Application).
/// </summary>
public class ArchitectureTests
{
    private const string Application = "SmartParking.Assistant.Application";
    private const string Infrastructure = "SmartParking.Assistant.Infrastructure";
    private const string Api = "SmartParking.Assistant.Api";

    [Fact]
    public void Domain_does_not_depend_on_other_layers_or_frameworks() =>
        AssertNoDependency(Types.InAssembly(typeof(PlateNumber).Assembly),
            Application, Infrastructure, Api, "Microsoft.Extensions", "Microsoft.AspNetCore", "System.Net.Http");

    [Fact]
    public void Application_does_not_depend_on_infrastructure_web_or_http() =>
        AssertNoDependency(Types.InAssembly(typeof(AssistantOrchestrator).Assembly),
            Infrastructure, Api, "Microsoft.AspNetCore", "System.Net.Http", "Microsoft.Extensions.Caching", "Microsoft.Extensions.Http");

    [Fact]
    public void Infrastructure_does_not_depend_on_api_or_aspnetcore() =>
        AssertNoDependency(Types.InAssembly(typeof(DependencyInjection).Assembly), Api, "Microsoft.AspNetCore");

    [Fact]
    public void Endpoints_use_application_ports_not_infrastructure()
    {
        // Ngoại lệ có chủ đích: DevLlmEndpoints (chỉ Development) xuất dữ liệu fine-tune đúng định dạng wire của
        // OpenAiCompatibleLlmClient. Program.cs (composition root) không nằm trong namespace Endpoints.
        var result = Types.InAssembly(typeof(AssistantEndpoints).Assembly)
            .That().ResideInNamespace($"{Api}.Endpoints")
            .And().DoNotHaveName(nameof(DevLlmEndpoints))
            .ShouldNot().HaveDependencyOn(Infrastructure)
            .GetResult();
        Assert.True(result.IsSuccessful, Describe(result));
    }

    private static void AssertNoDependency(Types types, params string[] forbidden)
    {
        var result = types.ShouldNot().HaveDependencyOnAny(forbidden).GetResult();
        Assert.True(result.IsSuccessful, Describe(result));
    }

    private static string Describe(TestResult result) =>
        "Vi phạm Dependency Rule: " + string.Join(", ", result.FailingTypeNames ?? []);
}
