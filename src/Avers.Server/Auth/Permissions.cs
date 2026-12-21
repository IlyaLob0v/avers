using System.Security.Claims;
using Avers.Domain;
using Microsoft.AspNetCore.Authorization;
using static Avers.Domain.RoleCatalog;

namespace Avers.Server.Auth;

/// <summary>Утверждения в токене, которые выдаёт сервер при входе.</summary>
public static class AversClaims
{
    public const string UserId = "avers:uid";
    public const string CanEditAccount = "avers:can_edit_account";
    public const string PasswordStamp = "avers:pwd";
    public const string InternetMobile = "avers:internet_mobile";

    public static Claim[] For(AppUser user, bool internetMobile = false) =>
    [
        new(ClaimTypes.Name, user.Login),
        new(ClaimTypes.Role, user.Role.ToString()),
        new(UserId, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new(CanEditAccount, user.CanEditAccount ? "true" : "false"),
        new(PasswordStamp, Stamp(user)),
        new(InternetMobile, internetMobile ? "true" : "false")
    ];

    /// <summary>Отпечаток хеша пароля: после смены пароля старые входы перестают действовать (<see cref="FreshUser"/>).</summary>
    public static string Stamp(AppUser user) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(user.PasswordHash)), 0, 8);

    public static UserRole? Role(this ClaimsPrincipal user) =>
        Enum.TryParse<UserRole>(user.FindFirstValue(ClaimTypes.Role), out var role) ? role : null;

    public static int AppUserId(this ClaimsPrincipal user) =>
        int.TryParse(user.FindFirstValue(UserId), System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : 0;

    public static bool CanEditAccountFlag(this ClaimsPrincipal user) =>
        user.FindFirstValue(CanEditAccount) == "true";
}

/// <summary>
/// Права проверяет сервер, клиент только прячет недоступные кнопки. Матрица модулей — <see cref="RoleCatalog"/>,
/// та же, что у оболочки.
/// </summary>
public static class Policies
{
    public const string SubscribersView = "subscribers.view";
    public const string PaymentsCreate = "payments.create";
    public const string PaymentsCancel = "payments.cancel";
    public const string PaymentsImport = "payments.import";
    public const string TicketsView = "tickets.view";
    public const string TicketsCreate = "tickets.create";
    public const string SubscribersEdit = "subscribers.edit";
    public const string SettingsEdit = "settings.edit";
    public const string HousesView = "houses.view";
    public const string HousesEdit = "houses.edit";
    public const string SchemesScreen = "schemes.screen";
    public const string SchemesEdit = "schemes.edit";
    public const string PhonebookEdit = "phonebook.edit";
    public const string UsersManage = "users.manage";
    public const string CourtCasesEdit = "court-cases.edit";
    public const string LegalView = "legal.view";
    public const string ReportsAccounting = "reports.accounting";

    public static void Add(AuthorizationOptions options)
    {
        // Адрес без своей политики требует вход. Без входа открыты только помеченные AllowAnonymous (вход, /health)
        // и страница /m/: статику отдаёт UseStaticFiles раньше проверки прав.
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        options.AddPolicy(SubscribersView, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Abon, AccessLevel.View)));
        options.AddPolicy(PaymentsCreate, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Abon, AccessLevel.View), new RecordPaymentRequirement()));
        options.AddPolicy(TicketsView, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Disp, AccessLevel.View)));
        options.AddPolicy(TicketsCreate, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Disp, AccessLevel.Edit)));
        // Договор и примечание правит тот же круг, что и лицевой счёт (REQ-ADS-11).
        options.AddPolicy(SubscribersEdit, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Abon, AccessLevel.View), new RecordPaymentRequirement()));
        options.AddPolicy(HousesView, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Anten, AccessLevel.View)));
        options.AddPolicy(HousesEdit, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Anten, AccessLevel.Edit)));
        // Смотреть схему может и роль «только на экране», но ей сервер отдаёт картинку с водяным знаком.
        options.AddPolicy(SchemesScreen, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Scheme, AccessLevel.ScreenOnly)));
        options.AddPolicy(SchemesEdit, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Scheme, AccessLevel.Edit)));
        options.AddPolicy(PhonebookEdit, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Phonebook, AccessLevel.Edit)));
        // Общие настройки (порог жёлтой подсветки) — администратор и начальник АДС.
        options.AddPolicy(SettingsEdit, p => p.RequireAuthenticatedUser()
            .RequireRole(nameof(UserRole.Administrator), nameof(UserRole.AdsHead)));
        options.AddPolicy(LegalView, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Legal, AccessLevel.View)));
        options.AddPolicy(CourtCasesEdit, p => p.RequireAuthenticatedUser()
            .AddRequirements(new ModuleAccessRequirement(AppModule.Legal, AccessLevel.Edit)));
        // Отменить ошибочную оплату — администратор и начальник АДС.
        options.AddPolicy(PaymentsCancel, p => p.RequireAuthenticatedUser()
            .RequireRole(nameof(UserRole.Administrator), nameof(UserRole.AdsHead)));
        options.AddPolicy(PaymentsImport, p => p.RequireAuthenticatedUser()
            .RequireRole(nameof(UserRole.Administrator), nameof(UserRole.AdsHead)));
        // Итоги месяца для 1С — администратор и начальник АДС; роль бухгалтерии ждёт ответа (Q-21).
        options.AddPolicy(ReportsAccounting, p => p.RequireAuthenticatedUser()
            .RequireRole(nameof(UserRole.Administrator), nameof(UserRole.AdsHead)));
        options.AddPolicy(UsersManage, p => p.RequireAuthenticatedUser().RequireRole(nameof(UserRole.Administrator)));
    }

    /// <summary>
    /// Кто может вносить оплату — как в оболочке (<c>MainViewModel.RecordPayment</c>):
    /// администратор, начальник АДС или пользователь с правом правки лицевого счёта.
    /// </summary>
    public static bool CanRecordPayment(UserRole role, bool canEditAccount) =>
        role is not (UserRole.Accountant or UserRole.ChiefAccountant) &&
        (canEditAccount || role is UserRole.Administrator or UserRole.AdsHead);

    public static bool HasAccess(UserRole role, AppModule module, AccessLevel minimum)
    {
        if (!Can(role, module, out var level))
            return false;
        // «Только на экране» — не просмотр: исходный файл такой роли не отдаётся (REQ-MECH-02).
        return minimum switch
        {
            AccessLevel.Edit => level == AccessLevel.Edit,
            AccessLevel.View => level is AccessLevel.View or AccessLevel.Edit,
            _ => true
        };
    }
}

public sealed record ModuleAccessRequirement(AppModule Module, AccessLevel Minimum) : IAuthorizationRequirement;

public sealed record RecordPaymentRequirement : IAuthorizationRequirement;

public sealed class AversAuthorizationHandler : IAuthorizationHandler
{
    public Task HandleAsync(AuthorizationHandlerContext context)
    {
        var role = context.User.Role();
        if (role is null)
            return Task.CompletedTask;

        foreach (var requirement in context.PendingRequirements.ToList())
        {
            var ok = requirement switch
            {
                ModuleAccessRequirement m => Policies.HasAccess(role.Value, m.Module, m.Minimum),
                RecordPaymentRequirement => Policies.CanRecordPayment(role.Value, context.User.CanEditAccountFlag()),
                _ => (bool?)null
            };
            if (ok == true)
                context.Succeed(requirement);
        }
        return Task.CompletedTask;
    }
}
