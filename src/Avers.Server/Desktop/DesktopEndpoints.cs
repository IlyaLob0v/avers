using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Avers.Contracts;
using Avers.Data;
using Avers.Domain;
using Avers.Server.Auth;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Desktop;

/// <summary>Что нужно настольной программе сверх общего API: снимок базы после входа и паспорт дома.</summary>
public static class DesktopEndpoints
{
    public static void MapDesktop(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").WithTags("Настольная программа").RequireAuthorization();

        api.MapGet("/desktop/snapshot", Snapshot);
        api.MapGet("/desktop/build", (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            var assembly = typeof(DesktopEndpoints).Assembly;
            return TypedResults.Json(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString(3));
        });
        api.MapPut("/houses/{id:int}/passport", SavePassport).RequireAuthorization(Policies.HousesEdit);
    }

    /// <summary>Справочники без связей, только положенные роли; абонентов и заявок в снимке нет, они грузятся частями.</summary>
    private static async Task<Results<JsonHttpResult<AversSnapshot>, ForbidHttpResult>> Snapshot(
        ClaimsPrincipal user, bool? compact, AversDbContext db, CancellationToken ct) =>
        user.Role() is { } role
            ? TypedResults.Json(await AversSnapshot.LoadAsync(db, role, ct), compact == true ? CompactSnapshot : null)
            : TypedResults.Forbid();

    // Только для снимка. Клиент сам связывает дома и восстанавливает пустые поля конструктором House.
    private static readonly JsonSerializerOptions CompactSnapshot = new(new Microsoft.AspNetCore.Http.Json.JsonOptions().SerializerOptions)
    {
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            if (info.Type != typeof(House)) return;
            var empty = new House();
            foreach (var property in info.Properties)
            {
                var initial = property.Get?.Invoke(empty);
                // Serviced по умолчанию true, поэтому фактическое false обязательно передаём.
                property.ShouldSerialize = (_, value) => property.Set != null && !Equals(value, initial)
                    && value is not System.Collections.ICollection { Count: 0 };
            }
        })
    };

    private static async Task<Results<NoContent, NotFound, ValidationProblem>> SavePassport(
        int id, HousePassportRequest request, ClaimsPrincipal user, AversDbContext db, TimeProvider time, CancellationToken ct)
    {
        var o = request.Organization;
        var fields = new[] { request.Antennas, request.AerialCables, request.Amplifiers, request.PowerSupplies, request.TechFloorKey, request.OtherNotes,
            request.OpenFault, request.OpenFaultReason };
        if (fields.Any(f => f is { Length: > 1000 }))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["passport"] = ["Поле паспорта — не длиннее 1000 символов."] });
        if (o is not null && (string.IsNullOrWhiteSpace(o.Name) || new[] { o.Name, o.Branch, o.Address, o.Phones, o.HeadName, o.EngineerName }.Any(f => f is { Length: > 200 })))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["organization"] = ["Название организации обязательно, поля — не длиннее 200 символов."] });

        var draft = new House
        {
            Antennas = request.Antennas ?? "",
            AerialCables = request.AerialCables ?? "",
            Amplifiers = request.Amplifiers ?? "",
            PowerSupplies = request.PowerSupplies ?? "",
            TechFloorKey = request.TechFloorKey ?? "",
            OtherNotes = request.OtherNotes ?? "",
            OpenFault = request.OpenFault,
            OpenFaultReason = request.OpenFaultReason,
            OpenFaultPlannedFix = request.OpenFaultPlannedFix,
            Organization = o is not null
                ? new Organization { Name = o.Name ?? "", Branch = o.Branch ?? "", Address = o.Address ?? "", Phones = o.Phones ?? "", HeadName = o.HeadName ?? "", EngineerName = o.EngineerName ?? "" }
                : null
        };
        if (!HousePassport.Save(db, id, draft, ChangeLog.Who(db, user.AppUserId()), time.GetUtcNow(), request.Revision, request.OrganizationRevision))
            return TypedResults.NotFound();
        return TypedResults.NoContent();
    }
}
