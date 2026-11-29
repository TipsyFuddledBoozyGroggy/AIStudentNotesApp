using Tether.Courses.Application;
using Tether.Courses.Contracts;
using Tether.Courses.Persistence;
using Tether.SharedKernel;
using Tether.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tether.Courses;

/// <summary>Public surface of the Courses module. Everything else in this assembly is internal.</summary>
public static class CoursesModule
{
    public static WebApplicationBuilder AddCoursesModule(this WebApplicationBuilder builder)
    {
        var cs = builder.Configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default is required.");
        builder.Services.AddDbContext<CoursesDbContext>((sp, o) => o
            .UseNpgsql(cs, n => n.MigrationsHistoryTable("__ef_migrations_history", CoursesDbContext.Schema))
            .AddInterceptors(sp.GetRequiredService<OwnershipSaveChangesInterceptor>()));
        builder.Services.AddScoped<ICourseOwnership, CourseOwnership>();
        builder.Services.AddScoped<Tether.SharedKernel.Account.IAccountDataExporter, CoursesAccountExporter>(); // account.v1 section 4
        builder.Services.AddSingleton(sp => new ETagService(ETagKey(builder.Configuration, sp.GetRequiredService<Tether.SharedKernel.Security.DerivedKeys>())));
        return builder;
    }

    /// <summary>HKDF sub-key of the per-environment root secret (B1-11). <c>Security:ETagKey</c> (base64, >= 32 bytes) remains an optional explicit override.</summary>
    private static byte[] ETagKey(IConfiguration config, Tether.SharedKernel.Security.DerivedKeys keys)
    {
        if (config["Security:ETagKey"] is not { Length: > 0 } b64) return keys.Derive(Tether.SharedKernel.Security.DerivedKeys.Labels.ETag);
        var key = Convert.FromBase64String(b64);
        return key.Length >= 32 ? key : throw new InvalidOperationException("Security:ETagKey must decode to at least 32 bytes.");
    }

    public static IEndpointRouteBuilder MapCoursesEndpoints(this IEndpointRouteBuilder api)
    {
        CourseEndpoints.Map(api);
        return api;
    }

    public static async Task MigrateCoursesAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<CoursesDbContext>().Database.MigrateAsync(ct);
    }
}

internal sealed class CourseOwnership(CoursesDbContext db, ICurrentUser currentUser) : ICourseOwnership
{
    public async Task<bool> IsOwnedByAsync(Guid userId, Guid courseId, CancellationToken ct = default)
    {
        if (currentUser.UserId != userId) return false;
        return await db.Courses.AnyAsync(c => c.Id == courseId && c.UserId == userId, ct);
    }
}
