using ShineMusic.Tools.Contracts;

if (args.Any(arg => arg is not "--check" and not "--help"))
{
    Console.Error.WriteLine("用法：dotnet run --project <ContractGenerator.csproj> -- [--check]");
    return 2;
}
if (args.Contains("--help", StringComparer.Ordinal))
{
    Console.WriteLine("从后端 record 生成 App / Web 类型契约；--check 只检查漂移，不写文件。");
    return 0;
}
try
{
    var root = ContractGenerator.FindRoot(Directory.GetCurrentDirectory());
    var body = ContractGenerator.Generate(root);
    var validation = ContractGenerator.GenerateValidation(root);
    var outputs = new[]
    {
        ("ShineMusicApp/src/types/api.generated.ts", body),
        ("ShineMusicWeb/src/types/api.generated.ts", body),
        ("ShineMusicApp/src/types/api.validation.generated.ts", validation),
        ("ShineMusicWeb/src/types/api.validation.generated.ts", validation)
    };
    var drift = false;
    foreach (var (relative, content) in outputs)
    {
        var path = Path.Combine(root, relative);
        if (args.Contains("--check", StringComparer.Ordinal))
        {
            if (!File.Exists(path) || File.ReadAllText(path).ReplaceLineEndings("\n") != content)
            {
                Console.Error.WriteLine($"漂移：{relative} 与当前后端契约不一致，请运行 yarn gen:contracts。");
                drift = true;
            }
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
            Console.WriteLine($"已生成 {relative}");
        }
    }
    if (!drift) Console.WriteLine("契约类型及运行时校验与后端一致（App / Web）。");
    return drift ? 1 : 0;
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
