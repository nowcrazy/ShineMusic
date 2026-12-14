// --create-admin 命令处理服务：创建管理员账号（注册仍采用邀请制）。
// 不限制“库中必须没有用户”：首次部署与后续追加管理员共用同一入口，可重复执行；
// 用户名/邮箱的唯一性仍由 UserService.CreateAsync 校验，重复凭证会直接报错。
// 支持两种模式：
//   1) 环境变量非交互模式：ADMIN_EMAIL / ADMIN_USERNAME / ADMIN_NAME / ADMIN_PASSWORD / ADMIN_PASSWORD_CONFIRMATION
//   2) 交互模式：未设置环境变量时，控制台提示输入
// 流程结束后由调用方决定是否退出进程（Program.cs 中执行完 return，不启动 Web 主机）。

using System.Text;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using SqlSugar;

namespace ShineMusic.Api.Services;

/// <summary>管理员账号创建命令。</summary>
public class CreateAdminCommand
{
    private readonly ISqlSugarClient _sqlSugar;
    private readonly UserService _userService;

    public CreateAdminCommand(ISqlSugarClient sqlSugar, UserService userService)
    {
        _sqlSugar = sqlSugar;
        _userService = userService;
    }

    /// <summary>
    /// 执行管理员创建。返回 true 表示成功，false 表示失败（已向 Console.Error 输出原因）。
    /// </summary>
    public async Task<bool> ExecuteAsync()
    {
        // 优先从环境变量读取（非交互/自动化场景），缺失则回退到控制台交互输入。
        // username 与 email 均为登录凭证（登录时可二选一 + password），需分别设置；
        // displayName 为昵称，仅用于展示。
        var email = Environment.GetEnvironmentVariable("ADMIN_EMAIL");
        var userName = Environment.GetEnvironmentVariable("ADMIN_USERNAME");
        var displayName = Environment.GetEnvironmentVariable("ADMIN_NAME");
        var password = Environment.GetEnvironmentVariable("ADMIN_PASSWORD");
        var passwordConfirmation = Environment.GetEnvironmentVariable("ADMIN_PASSWORD_CONFIRMATION");

        if (Console.IsInputRedirected &&
            (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(userName) ||
             string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(password) ||
             string.IsNullOrWhiteSpace(passwordConfirmation)))
        {
            Console.Error.WriteLine("管理员信息不完整且标准输入已重定向。请在交互终端运行 --create-admin，或为当前进程设置 ADMIN_EMAIL、ADMIN_USERNAME、ADMIN_NAME、ADMIN_PASSWORD 和 ADMIN_PASSWORD_CONFIRMATION。");
            return false;
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            Console.Write("管理员邮箱：");
            email = Console.ReadLine()?.Trim();
        }
        if (string.IsNullOrWhiteSpace(userName))
        {
            Console.Write("用户名（登录名）：");
            userName = Console.ReadLine()?.Trim();
        }
        if (string.IsNullOrWhiteSpace(displayName))
        {
            Console.Write("显示昵称：");
            displayName = Console.ReadLine()?.Trim();
        }
        if (string.IsNullOrWhiteSpace(password))
        {
            Console.Write("密码：");
            password = ReadPassword();
            Console.WriteLine();
        }
        if (string.IsNullOrWhiteSpace(passwordConfirmation))
        {
            Console.Write("确认密码：");
            passwordConfirmation = ReadPassword();
            Console.WriteLine();
        }
        // username 与 email 均为登录凭证且各自唯一，必须分别填写，不做 fallback。
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(passwordConfirmation))
        {
            Console.Error.WriteLine("邮箱、用户名、显示昵称、密码和确认密码均为必填项。");
            return false;
        }
        if (!string.Equals(password, passwordConfirmation, StringComparison.Ordinal))
        {
            Console.Error.WriteLine("两次输入的密码不一致，未创建管理员账号。");
            return false;
        }

        var admin = new ApplicationUser
        {
            Email = email,
            UserName = userName,
            DisplayName = displayName,
            EmailConfirmed = true
        };
        // 建用户与授予 admin 角色放在同一事务内，任一步失败都整体回滚，避免留下无角色的残留账号。
        await _sqlSugar.Ado.BeginTranAsync();
        try
        {
            var createResult = await _userService.CreateAsync(admin, password);
            if (!createResult.Succeeded)
            {
                await _sqlSugar.Ado.RollbackTranAsync();
                Console.Error.WriteLine(string.Join(Environment.NewLine, createResult.Errors.Select(error => error.Description)));
                return false;
            }

            var roleResult = await _userService.AddToRoleAsync(admin.Id, "admin");
            if (!roleResult.Succeeded)
            {
                await _sqlSugar.Ado.RollbackTranAsync();
                Console.Error.WriteLine(string.Join(Environment.NewLine, roleResult.Errors.Select(error => error.Description)));
                return false;
            }

            await _sqlSugar.Ado.CommitTranAsync();
        }
        catch
        {
            await _sqlSugar.Ado.RollbackTranAsync();
            throw;
        }
        Console.WriteLine($"管理员账号创建成功：{admin.UserName}（{admin.Email}）。");
        return true;
    }

    /// <summary>控制台无回显读取密码（拦截按键、支持退格）。</summary>
    private static string ReadPassword()
    {
        var password = new StringBuilder();
        ConsoleKeyInfo key;
        while ((key = Console.ReadKey(intercept: true)).Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace && password.Length > 0)
                password.Length--;
            else if (!char.IsControl(key.KeyChar))
                password.Append(key.KeyChar);
        }
        return password.ToString();
    }
}
