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
    string[] outputs = ["ShineMusicApp/src/types/api.generated.ts", "ShineMusicWeb/src/types/api.generated.ts"];
    var drift = false;
    foreach (var relative in outputs)
    {
        var path = Path.Combine(root, relative);
        if (args.Contains("--check", StringComparer.Ordinal))
        {
            if (!File.Exists(path) || File.ReadAllText(path).ReplaceLineEndings("\n") != body)
            {
                Console.Error.WriteLine($"漂移：{relative} 与当前后端契约不一致，请运行 yarn gen:contracts。");
                drift = true;
            }
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, body, new System.Text.UTF8Encoding(false));
            Console.WriteLine($"已生成 {relative}");
        }
    }
    if (!drift) Console.WriteLine("契约类型与后端一致（App / Web 两份）。");
    return drift ? 1 : 0;
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
