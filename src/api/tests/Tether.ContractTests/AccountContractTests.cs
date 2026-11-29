using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace Tether.ContractTests;

/// <summary>
/// account.v1 (docs/API_CONTRACTS_ACCOUNT.md, FROZEN, ADR-021 as amended by LD-2026-11-29): schema and fixture checks for the API part.
/// Fixtures live in account.v1/fixtures/{valid,invalid}, named "{schema-basename}--{case}.json". The export file schemas (contract section 7,
/// export-*) come with the export slice; until then the folder must not pretend to have them. Behaviour (check order, the transaction, the
/// sweep) is tested in Tether.IntegrationTests (AccountErasureTests, DeletionAndExportSweepTests).
/// </summary>
public sealed partial class AccountContractTests
{
    private static readonly string ContractsDir = FindContractsDir();
    private static readonly string SchemaDir = Path.Combine(ContractsDir, "account.v1");
    private static readonly string FixtureDir = Path.Combine(SchemaDir, "fixtures");
    private static readonly Lazy<(EvaluationOptions Options, Dictionary<string, JsonSchema> Schemas)> Registry = new(BuildRegistry);

    private static string FindContractsDir()
    {
        var env = Environment.GetEnvironmentVariable("TETHER_CONTRACTS_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "src", "shared", "contracts");
            if (Directory.Exists(candidate)) return candidate;
            candidate = Path.Combine(d.FullName, "shared", "contracts");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("src/shared/contracts not found; set TETHER_CONTRACTS_DIR.");
    }

    private static string RepoFile(params string[] parts)
    {
        for (var d = new DirectoryInfo(ContractsDir); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine([d.FullName, .. parts]);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        Assert.Fail(string.Join("/", parts) + " was not found; mount the repository root (this test must not pass vacuously).");
        return "";
    }

    private static string DocText() => RepoFile("docs", "API_CONTRACTS_ACCOUNT.md");

    private static string Section(string doc, string heading, string next)
    {
        var start = doc.IndexOf(heading, StringComparison.Ordinal);
        var end = doc.IndexOf(next, start + 1, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"section '{heading}' not found");
        return doc[start..end];
    }

    private static (EvaluationOptions Options, Dictionary<string, JsonSchema> Schemas) BuildRegistry()
    {
        Assert.True(Directory.Exists(SchemaDir), "src/shared/contracts/account.v1 does not exist");
        var options = new EvaluationOptions { OutputFormat = OutputFormat.List, EvaluateAs = SpecVersion.Draft202012 };
        var schemas = new Dictionary<string, JsonSchema>();
        foreach (var file in Directory.GetFiles(SchemaDir, "*.schema.json"))
        {
            var schema = JsonSchema.FromText(File.ReadAllText(file));
            schemas[Path.GetFileName(file)[..^".schema.json".Length]] = schema;
            options.SchemaRegistry.Register(schema);
        }
        return (options, schemas);
    }

    private static IEnumerable<string> SchemaNames() =>
        Directory.GetFiles(SchemaDir, "*.schema.json").Select(f => Path.GetFileName(f)[..^".schema.json".Length]).Order(StringComparer.Ordinal);

    private static JsonNode Schema(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(SchemaDir, name + ".schema.json")))!;

    public static IEnumerable<object[]> Fixtures(string kind) =>
        Directory.GetFiles(Path.Combine(FixtureDir, kind), "*.json").Order(StringComparer.Ordinal).Select(f => new object[] { Path.GetFileName(f) });

    public static IEnumerable<object[]> ValidFixtures() => Fixtures("valid");
    public static IEnumerable<object[]> InvalidFixtures() => Fixtures("invalid");

    private static bool Validate(string fixtureFile, string kind)
    {
        var (options, schemas) = Registry.Value;
        var i = fixtureFile.IndexOf("--", StringComparison.Ordinal);
        Assert.True(i > 0, $"Fixture {fixtureFile} must be named '{{schema}}--{{case}}.json'");
        var name = fixtureFile[..i];
        Assert.True(schemas.TryGetValue(name, out var schema), $"No schema '{name}' for fixture {fixtureFile}");
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureDir, kind, fixtureFile)));
        return schema!.Evaluate(node, options).IsValid;
    }

    [Theory, MemberData(nameof(ValidFixtures))]
    public void Valid_fixture_passes(string file) => Assert.True(Validate(file, "valid"), $"{file} should be valid");

    [Theory, MemberData(nameof(InvalidFixtures))]
    public void Invalid_fixture_fails(string file) => Assert.False(Validate(file, "invalid"), $"{file} should be rejected");

    [Fact]
    public void The_folder_has_the_six_api_schemas_with_their_ids_and_each_has_valid_and_invalid_fixtures()
    {
        var names = SchemaNames().ToList();
        Assert.Equal(["account-common", "account-data-controls", "account-erasure-request", "account-erasure-response", "account-export-request", "account-problem"], names);
        foreach (var n in names)
        {
            Assert.Equal($"https://schemas.tether.invalid/account.v1/{n}.schema.json", Schema(n)["$id"]!.GetValue<string>());
            Assert.Equal("https://json-schema.org/draft/2020-12/schema", Schema(n)["$schema"]!.GetValue<string>());
        }
        foreach (var n in names.Where(n => n != "account-common"))
        {
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(FixtureDir, "valid"), n + "--*.json"));
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(FixtureDir, "invalid"), n + "--*.json"));
        }
    }

    [Fact]
    public void The_export_file_schemas_of_section_7_are_listed_as_to_come_and_are_not_faked()
    {
        var doc = Section(DocText(), "## 7. Schemas", "## 8.");
        var exportSchemas = ExportSchemaPattern().Matches(doc).Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Equal(["export-manifest", "export-account", "export-courses", "export-lecture", "export-syllabus", "export-records"], exportSchemas);
        var readme = File.ReadAllText(Path.Combine(SchemaDir, "README.md"));
        var toCome = readme[readme.IndexOf("To come", StringComparison.Ordinal)..];
        foreach (var s in exportSchemas)
        {
            Assert.Contains("`" + s + "`", toCome);
            Assert.False(File.Exists(Path.Combine(SchemaDir, s + ".schema.json")), s + " exists: remove it from the 'to come' list and from this test");
        }
        // every API schema the document names exists
        foreach (Match m in ApiSchemaPattern().Matches(doc))
            Assert.True(File.Exists(Path.Combine(SchemaDir, m.Groups[1].Value + ".schema.json")), m.Groups[1].Value + " is named in section 7 but missing");
    }

    [Fact]
    public void The_four_bad_erasure_bodies_of_section_7_are_invalid_fixtures()
    {
        foreach (var c in new[] { "delete-everything-false", "true-as-a-string", "extra-member", "empty-object" })
            Assert.True(File.Exists(Path.Combine(FixtureDir, "invalid", $"account-erasure-request--{c}.json")), c);
    }

    [Fact]
    public void Every_object_rejects_unknown_members()
    {
        void Walk(JsonNode? node, string where)
        {
            if (node is JsonObject o)
            {
                if (o["type"] is JsonValue t && t.GetValue<string>() == "object")
                    Assert.True(o["additionalProperties"]?.GetValue<bool>() == false, $"{where}: object without additionalProperties:false");
                foreach (var kv in o) Walk(kv.Value, where + "/" + kv.Key);
            }
            else if (node is JsonArray a) foreach (var i in a) Walk(i, where);
        }
        foreach (var n in SchemaNames()) Walk(Schema(n), n);
    }

    [Fact]
    public void instant_is_a_byte_identical_copy_of_the_auth_v1_timestamp()
    {
        var auth = JsonNode.Parse(File.ReadAllText(Path.Combine(ContractsDir, "auth.v1", "auth-common.schema.json")))!["$defs"]!["timestamp"]!;
        Assert.Equal(auth.ToJsonString(), Schema("account-common")["$defs"]!["instant"]!.ToJsonString());
    }

    [Fact]
    public void The_problem_code_table_of_section_6_equals_the_schema_in_order_and_every_text_is_pinned()
    {
        var table = Section(DocText(), "## 6. Problem codes", "## 7.");
        var rows = ProblemRowPattern().Matches(table).Select(m => (Code: m.Groups[1].Value, Status: int.Parse(m.Groups[2].Value), Detail: m.Groups[3].Value)).ToList();
        var schema = Schema("account-problem");
        var codes = schema["properties"]!["code"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(rows.Select(r => r.Code).ToList(), codes);
        Assert.Equal(12, codes.Count);

        var source = RepoFile("src", "api", "src", "Tether.SharedKernel", "Http", "ApiProblem.cs");
        var invalidStateText = Regex.Match(source, "InvalidStateText = \"([^\"]+)\"").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(invalidStateText));
        // internal_error is the host exception handler's own text (AER-07 added the row: erasure only, COMMIT outcome not readable)
        var host = RepoFile("src", "api", "src", "Tether.Host", "Program.cs");
        var internalErrorText = Regex.Match(host, "\"internal_error\", \"([^\"]+)\"").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(internalErrorText));
        var unquoted = new Dictionary<string, string> { ["invalid_state"] = invalidStateText, ["internal_error"] = internalErrorText };
        var pins = schema["allOf"]!.AsArray().ToDictionary(
            p => p!["if"]!["properties"]!["code"]!["const"]!.GetValue<string>(),
            p => p!["then"]!["properties"]!);
        Assert.Equal(codes.Order(StringComparer.Ordinal), pins.Keys.Order(StringComparer.Ordinal));
        foreach (var (code, status, detail) in rows)
        {
            var pin = pins[code];
            // the first quoted string of the detail column; the invalid_state and internal_error rows name the host's existing text instead
            var quoted = Regex.Match(detail, "^\"([^\"]+)\"");
            Assert.True(quoted.Success || unquoted.ContainsKey(code), code + ": no quoted detail in the table");
            var text = quoted.Success ? quoted.Groups[1].Value : unquoted[code];
            Assert.Equal(status, pin["status"]!["const"]!.GetValue<int>());
            Assert.Equal(text, pin["title"]!["const"]!.GetValue<string>());
            Assert.Equal(text, pin["detail"]!["const"]!.GetValue<string>());
            Assert.Equal("https://errors.tether.invalid/" + code, pin["type"]!["const"]!.GetValue<string>());
            // "the existing codes are the host's own, with their texts as written there today"; the two new ones are marked (new)
            var isNew = Regex.IsMatch(table, $"\\| `{code}` \\(new\\) \\|");
            if (!isNew) Assert.Contains(code == "invalid_state" ? invalidStateText : "\"" + text + "\"", code == "internal_error" ? host : source);
        }
        Assert.Equal(["reauth_required", "export_too_large"], rows.Select(r => r.Code).Where(c => Regex.IsMatch(table, $"\\| `{c}` \\(new\\) \\|")).ToArray());
    }

    [Fact]
    public void The_route_table_of_section_2_has_exactly_the_three_routes_and_every_error_code_named_there_is_in_the_closed_set()
    {
        var section = Section(DocText(), "## 2. Routes", "## 3.");
        var routes = RouteRowPattern().Matches(section).Select(m => m.Groups[1].Value + " " + m.Groups[2].Value).ToList();
        Assert.Equal(["GET /me/data-controls", "POST /me/export", "POST /me/erasure"], routes);
        var codes = Schema("account-problem")["properties"]!["code"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).ToHashSet();
        foreach (Match m in CodeInBackticksPattern().Matches(section))
            if (m.Groups[1].Value.Contains('_') && !m.Groups[1].Value.StartsWith("account", StringComparison.Ordinal))
                Assert.Contains(m.Groups[1].Value, codes);
    }

    [Fact]
    public void No_schema_can_carry_an_email_name_subject_title_text_or_user_or_login_session_id()
    {
        var banned = new[] { "email", "displayName", "name", "subject", "sub", "externalSubject", "title", "text", "userId", "user", "loginSessionId",
            "authSessionId", "sessionCookie", "cookie", "token", "courseId", "courseName", "freshUntil", "signInFreshUntil" };
        var found = new List<string>();
        void Walk(JsonNode? node, string schema)
        {
            if (node is JsonObject o)
            {
                if (o["properties"] is JsonObject props)
                    foreach (var p in props)
                        if (banned.Contains(p.Key, StringComparer.OrdinalIgnoreCase) && schema != "account-problem") found.Add(schema + ":" + p.Key);
                foreach (var kv in o) Walk(kv.Value, schema);
            }
            else if (node is JsonArray a) foreach (var i in a) Walk(i, schema);
        }
        foreach (var n in SchemaNames()) Walk(Schema(n), n);
        Assert.True(found.Count == 0, "forbidden property: " + string.Join(", ", found));
        // the problem body has exactly the host's members (title is the fixed text pinned per code above, never free text)
        Assert.Equal(["code", "detail", "status", "title", "traceId", "type"],
            Schema("account-problem")["properties"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void The_erasure_request_is_the_constant_true_and_the_response_has_no_deleting_state()
    {
        var flag = Schema("account-erasure-request")["properties"]!["confirm"]!["properties"]!["deleteEverything"]!;
        Assert.True(flag["const"]!.GetValue<bool>());
        Assert.Equal("deleted", Schema("account-erasure-response")["properties"]!["state"]!["const"]!.GetValue<string>());
        Assert.Equal(0, Schema("account-export-request")["maxProperties"]!.GetValue<int>());
        Assert.False(Schema("account-data-controls")["properties"]!["googleCopiesPossible"]!["const"]!.GetValue<bool>());
        Assert.Equal(600, Schema("account-data-controls")["properties"]!["recentSignIn"]!["properties"]!["windowSeconds"]!["const"]!.GetValue<int>());
    }

    [GeneratedRegex("(?<![a-z-])(export-[a-z]+)\\.schema\\.json")]
    private static partial Regex ExportSchemaPattern();

    [GeneratedRegex("^(account-[a-z-]+)\\.schema\\.json", RegexOptions.Multiline)]
    private static partial Regex ApiSchemaPattern();

    [GeneratedRegex("^\\| `([a-z_]+)`(?: \\(new\\))? \\| (\\d{3}) \\| (.+?) \\|\\s*$", RegexOptions.Multiline)]
    private static partial Regex ProblemRowPattern();

    [GeneratedRegex("^\\| (GET|POST) \\| `([^`]+)` \\|", RegexOptions.Multiline)]
    private static partial Regex RouteRowPattern();

    [GeneratedRegex("`([a-z_]+)`")]
    private static partial Regex CodeInBackticksPattern();
}
