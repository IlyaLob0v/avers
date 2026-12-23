using Avers.Data;
using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Hosting;

/// <summary>
/// Команды администратора без запуска веб-сервера: <c>Avers.Server set-password &lt;логин&gt;</c>,
/// <c>Avers.Server map-import &lt;адреса.json&gt;</c>.
/// Новый пароль читается из стандартного ввода, чтобы не оставаться в истории команд.
/// В пустой базе (первая установка) команда заводит этого сотрудника администратором.
/// </summary>
public static class AdminCommands
{
    public const int MinPasswordLength = UserAccounts.MinPasswordLength;

    public static bool TryRun(string[] args, out Func<IServiceProvider, Task<int>> command)
    {
        command = args switch
        {
            ["set-password", var login] => services => SetPasswordAsync(services, login, Console.In),
            ["finance-user", var login, var role, var name] => services =>
                CreateFinanceUserAsync(services, login, role, name, Console.In),
            ["finance-disable", var login] => services => DisableFinanceUserAsync(services, login),
            ["demo-passwords"] => services => DemoPasswordsAsync(services, Console.Out),
            ["map-import", var file] => services => MapImportAsync(services, file, Console.Out),
            _ => null!
        };
        return command is not null;
    }

    public static async Task<int> CreateFinanceUserAsync(IServiceProvider services, string login, string role,
        string name, TextReader input)
    {
        login = login.Trim();
        name = name.Trim();
        if (role is not ("Accountant" or "ChiefAccountant") || login.Length is 0 or > 40 || name.Length is 0 or > 160)
        {
            Console.Error.WriteLine("Нужны новый логин, Accountant или ChiefAccountant и имя сотрудника.");
            return 2;
        }
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AversDbContext>();
        if (!await db.Users.AnyAsync(u => u.Role == UserRole.Administrator && !u.IsDisabled) ||
            await db.Users.AnyAsync(u => u.Login == login))
        {
            Console.Error.WriteLine("Сначала создайте администратора. Для бухгалтерии нужен отдельный свободный логин.");
            return 2;
        }
        var password = await input.ReadLineAsync();
        if (string.IsNullOrWhiteSpace(password) || password.Length < 12)
        {
            Console.Error.WriteLine("Введите пароль не короче 12 символов через стандартный ввод.");
            return 2;
        }
        var user = new AppUser
        {
            Login = login,
            DisplayName = name,
            Role = Enum.Parse<UserRole>(role),
            Department = "Бухгалтерия",
            PasswordHash = Password.Hash(password),
            CanEditAccount = false
        };
        db.Users.Add(user);
        ChangeLog.Add(db, services.GetRequiredService<TimeProvider>().GetUtcNow(), "finance-user",
            "Новый сотрудник", $"Сотрудник {login}", [RoleCatalog.Title(user.Role)]);
        await db.SaveChangesAsync();
        Console.WriteLine($"Создан сотрудник {user.Id}. Назначьте организации в Avers:Finance:Users:{user.Id}.");
        return 0;
    }

    public static async Task<int> DisableFinanceUserAsync(IServiceProvider services, string login)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AversDbContext>();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Login == login);
        if (user?.Role is not (UserRole.Accountant or UserRole.ChiefAccountant)) return 2;
        user.IsDisabled = true;
        ChangeLog.Add(db, services.GetRequiredService<TimeProvider>().GetUtcNow(), "finance-disable",
            "Изменение сотрудника", $"Сотрудник {login}", ["Отключён"]);
        await db.SaveChangesAsync();
        return 0;
    }

    /// <summary>
    /// Включённые сотрудники с учебным паролем <c>avers</c> (по одному логину в строке). Код 1 — такие есть.
    /// Им пользуется <c>avers-internet</c>: с учебным паролем из интернета вошёл бы кто угодно.
    /// </summary>
    public static async Task<int> DemoPasswordsAsync(IServiceProvider services, TextWriter output)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AversDbContext>();
        var users = await db.Users.AsNoTracking().Where(u => !u.IsDisabled).OrderBy(u => u.Login).ToListAsync();
        var weak = users.Where(u => Password.Verify(u, DemoSeeder.DemoPassword)).Select(u => u.Login).ToList();
        foreach (var login in weak)
            await output.WriteLineAsync(login);
        return weak.Count == 0 ? 0 : 1;
    }

    public static async Task<int> SetPasswordAsync(IServiceProvider services, string login, TextReader input)
    {
        var password = (await input.ReadLineAsync())?.TrimEnd('\r') ?? "";
        if (password.Length < MinPasswordLength)
        {
            await Console.Error.WriteLineAsync($"Пароль — не короче {MinPasswordLength} символов.");
            return 2;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AversDbContext>();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Login == login);
        if (user is null && !await db.Users.AnyAsync())
        {
            user = new AppUser { Login = login, DisplayName = "Администратор", Role = UserRole.Administrator, CanEditAccount = true };
            db.Users.Add(user);
        }
        if (user is null)
        {
            await Console.Error.WriteLineAsync($"Пользователя {login} нет. Есть: " +
                string.Join(", ", await db.Users.OrderBy(u => u.Login).Select(u => u.Login).ToListAsync()));
            return 1;
        }

        user.PasswordHash = Password.Hash(password);
        ChangeLog.Add(db, services.GetRequiredService<TimeProvider>().GetUtcNow(), "команда avers-password",
            "Изменение сотрудника", $"Сотрудник {login}", ["Пароль: изменён"]);
        await db.SaveChangesAsync();
        Console.WriteLine($"Пароль пользователя {login} изменён.");
        return 0;
    }

    /// <summary>Ставит на офлайн-карту дома без точки по адресам OpenStreetMap (ответ Overpass, его скачивает avers-map).</summary>
    public static async Task<int> MapImportAsync(IServiceProvider services, string file, TextWriter output)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AversDbContext>();
        await using var json = File.OpenRead(file);
        var result = HouseLocations.Import(db, HouseLocations.ReadOverpass(json), services.GetRequiredService<TimeProvider>().GetUtcNow());
        await output.WriteLineAsync($"Поставлено на карту домов: {result.Placed}. Не найдено по адресу: {result.NotFound.Count}.");
        foreach (var address in result.NotFound)
            await output.WriteLineAsync("  " + address);
        if (result.NotFound.Count > 0)
            await output.WriteLineAsync("Эти дома ставятся на карту вручную: раздел «Карта», «Дома без точки».");
        return 0;
    }
}
