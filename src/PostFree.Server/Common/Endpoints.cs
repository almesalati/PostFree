using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;

namespace PostFree.Server.Common;

/// <summary>One per feature; discovered by <see cref="EndpointExtensions.MapEndpoints"/> so Program.cs never changes.</summary>
public interface IEndpointGroup
{
    void Map(IEndpointRouteBuilder app);
}

public static class EndpointExtensions
{
    public static void MapEndpoints(this IEndpointRouteBuilder app)
    {
        foreach (var type in typeof(Program).Assembly.GetTypes()
                     .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IEndpointGroup))))
            ((IEndpointGroup)Activator.CreateInstance(type)!).Map(app);
    }

    public static string Id(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("Authenticated user has no id claim.");
}

public static class Problems
{
    public static ProblemHttpResult Forbidden(string title) => TypedResults.Problem(title: title, statusCode: StatusCodes.Status403Forbidden);
    public static ProblemHttpResult Conflict(string title) => TypedResults.Problem(title: title, statusCode: StatusCodes.Status409Conflict);
    public static ProblemHttpResult Gone(string title) => TypedResults.Problem(title: title, statusCode: StatusCodes.Status410Gone);

    public static ValidationProblem Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
}
