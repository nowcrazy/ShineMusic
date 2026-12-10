using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ShineMusic.Tools.Contracts;

public static partial class ContractGenerator
{
    public static string RenderValidation(IEnumerable<Contract> contracts)
    {
        var records = contracts.OrderBy(record => record.Name, StringComparer.Ordinal).ToArray();
        var counts = records.GroupBy(record => TsName(record.Name), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var aliases = records.ToDictionary(record => record.Name,
            record => counts[TsName(record.Name)] > 1 ? "Api" + record.Name : TsName(record.Name), StringComparer.Ordinal);
        var lines = new List<string> { ValidationRuntime.TrimEnd() + "\n" };
        foreach (var record in records)
        {
            var alias = aliases[record.Name];
            var generic = record.GenericParameters.Length == 0 ? "" : "<" + string.Join(", ", record.GenericParameters) + ">";
            var result = $"ApiContract<Api.{alias}{generic}>";
            lines.Add($"/** 来源：`{record.Source}` */");
            if (record.GenericParameters.Length == 0)
                lines.Add($"export const {alias}Contract: {result} = contract.object<Api.{alias}>({{");
            else
            {
                var parameters = string.Join(", ", record.GenericParameters.Select(parameter => $"contract{parameter}: ApiContract<{parameter}>"));
                lines.Add($"export function {alias}Contract{generic}({parameters}): {result} {{");
                lines.Add($"  return contract.object<Api.{alias}{generic}>({{");
            }
            var indent = record.GenericParameters.Length == 0 ? "  " : "    ";
            foreach (var property in record.Properties)
            {
                var type = SyntaxFactory.ParseTypeName(property.Type);
                var optional = type is NullableTypeSyntax ? ", optional: true" : "";
                var name = char.ToLowerInvariant(property.Name[0]) + property.Name[1..];
                lines.Add($"{indent}{name}: {{ contract: {ContractExpression(type, aliases, record.GenericParameters)}{optional} }},");
            }
            if (record.GenericParameters.Length == 0) lines.Add("})");
            else
            {
                lines.Add("  })");
                lines.Add("}");
            }
            lines.Add("");
        }
        return string.Join('\n', lines).ReplaceLineEndings("\n").TrimEnd() + "\n";
    }

    private static string ContractExpression(TypeSyntax type, Dictionary<string, string> aliases, string[] genericParameters)
    {
        if (type is NullableTypeSyntax nullable)
            return $"contract.nullable({ContractExpression(nullable.ElementType, aliases, genericParameters)})";
        if (type is ArrayTypeSyntax array)
        {
            var inner = ContractExpression(array.ElementType, aliases, genericParameters);
            foreach (var rank in array.RankSpecifiers)
            {
                if (rank.Rank != 1) throw new InvalidOperationException("Multidimensional arrays require an explicit JSON contract.");
                inner = $"contract.array({inner})";
            }
            return inner;
        }
        if (type is GenericNameSyntax generic)
        {
            var name = generic.Identifier.ValueText;
            var arguments = generic.TypeArgumentList.Arguments.Select(argument => ContractExpression(argument, aliases, genericParameters)).ToArray();
            if (name is "IReadOnlyList" or "IList" or "List" or "ICollection" or "IEnumerable") return $"contract.array({arguments[0]})";
            if (name is "IReadOnlyDictionary" or "IDictionary" or "Dictionary") return $"contract.record({arguments[1]})";
            if (!aliases.TryGetValue(name, out var alias))
                throw new InvalidOperationException($"Response validation requires an explicit contract for {type}.");
            return $"contract.lazy(() => {alias}Contract({string.Join(", ", arguments)}))";
        }
        var value = type.ToString();
        if (genericParameters.Contains(value, StringComparer.Ordinal)) return "contract" + value;
        if (Primitives.TryGetValue(value, out var primitive)) return "contract." + primitive;
        if (aliases.TryGetValue(value, out var reference)) return $"contract.lazy(() => {reference}Contract)";
        throw new InvalidOperationException($"Response validation requires an explicit contract for {value}.");
    }

    private const string ValidationRuntime = """
/**
 * 自动生成，请勿手工修改。与 api.generated.ts 一起来自后端 DTO。
 * 必填字段、类型、数组、可空值均在运行时校验；允许兼容性新增字段。
 * 运行 yarn gen:contracts 更新；yarn check:contracts 同时检查类型和校验规则。
 */
import type * as Api from './api.generated'

export interface ApiContract<T> {
  check(value: unknown, path?: string): void
  readonly __type?: T
}

export class ApiContractError extends Error {
  constructor(public readonly path: string, public readonly expected: string) {
    super(`Invalid API response at ${path}: expected ${expected}`)
    this.name = 'ApiContractError'
  }
}

type ContractField = { contract: ApiContract<unknown>; optional?: boolean }
const owns = (value: object, key: string) => Object.prototype.hasOwnProperty.call(value, key)

function checked<T>(validate: (value: unknown, path: string) => void): ApiContract<T> {
  return { check: (value, path = '$') => validate(value, path) }
}

function requireObject(value: unknown, path: string): asserts value is Record<string, unknown> {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) throw new ApiContractError(path, 'object')
}

export const contract = {
  string: checked<string>((value, path) => {
    if (typeof value !== 'string') throw new ApiContractError(path, 'string')
  }),
  number: checked<number>((value, path) => {
    if (typeof value !== 'number' || !Number.isFinite(value)) throw new ApiContractError(path, 'finite number')
  }),
  boolean: checked<boolean>((value, path) => {
    if (typeof value !== 'boolean') throw new ApiContractError(path, 'boolean')
  }),
  unknown: checked<unknown>(() => {}),
  empty: checked<void>((value, path) => {
    if (value !== undefined) throw new ApiContractError(path, 'undefined response data')
  }),
  array<T>(item: ApiContract<T>): ApiContract<T[]> {
    return checked((value, path) => {
      if (!Array.isArray(value)) throw new ApiContractError(path, 'array')
      value.forEach((entry, index) => item.check(entry, `${path}[${index}]`))
    })
  },
  nullable<T>(item: ApiContract<T>): ApiContract<T | null> {
    return checked((value, path) => { if (value !== null) item.check(value, path) })
  },
  object<T>(fields: Readonly<Record<string, ContractField>>): ApiContract<T> {
    return checked((value, path) => {
      requireObject(value, path)
      for (const [key, field] of Object.entries(fields)) {
        if (!owns(value, key)) {
          if (!field.optional) throw new ApiContractError(`${path}.${key}`, 'required field')
          continue
        }
        field.contract.check(value[key], `${path}.${key}`)
      }
    })
  },
  record<T>(item: ApiContract<T>): ApiContract<Record<string, T>> {
    return checked((value, path) => {
      requireObject(value, path)
      for (const [key, entry] of Object.entries(value)) item.check(entry, `${path}.${key}`)
    })
  },
  lazy<T>(factory: () => ApiContract<T>): ApiContract<T> {
    return checked((value, path) => factory().check(value, path))
  },
}

function requireEnvelope(value: unknown): asserts value is { data: unknown; error: unknown } {
  requireObject(value, '$')
  for (const key of ['data', 'error']) {
    if (!owns(value, key)) throw new ApiContractError(`$.${key}`, 'required envelope field')
  }
}

export function parseApiResponse<T>(value: unknown, payload: ApiContract<T>): T {
  requireEnvelope(value)
  if (value.error !== null) throw new ApiContractError('$.error', 'null in a successful response')
  payload.check(value.data, '$.data')
  return value.data as T
}

export function parseApiErrorResponse<T>(value: unknown, detail: ApiContract<T>): T {
  requireEnvelope(value)
  if (value.data !== null) throw new ApiContractError('$.data', 'null in an error response')
  detail.check(value.error, '$.error')
  return value.error as T
}

""";
}
