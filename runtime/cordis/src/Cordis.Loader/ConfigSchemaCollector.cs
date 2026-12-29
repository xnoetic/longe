using System.Text.Json.Nodes;
using Cordis.Loader;

namespace Cordis.Loader;

/// <summary>The generated document plus the diagnostics the host prints to stderr.</summary>
/// <param name="Document">The JSON Schema document; its <c>x-cordis</c> block mirrors upstream.</param>
/// <param name="Diagnostics">Ordered diagnostics (position-sorted like upstream).</param>
public sealed record ConfigSchemaResult(
    JsonObject Document,
    IReadOnlyList<JsonObject> Diagnostics)
{
    /// <summary>Upstream <c>x-cordis.complete</c>: no errors, partials, or ambiguous names.</summary>
    public bool Complete
        => Document["x-cordis"]?["complete"]?.GetValue<bool>() == true;
}

/// <summary>
/// Builds the <c>--dump-config-schema</c> JSON document from collected composition rows —
/// the longe counterpart of upstream <c>collect.ts</c>+<c>document.ts</c>. Rows resolve
/// plugin names through the catalog's config types; a name carrying more than one projected
/// config produces a union whose ambiguity is reported and marks the dump incomplete —
/// upstream's per-tree resolution analog (test fixtures reach it through the resolver seam;
/// the shipped catalog maps each name to exactly one type).
/// </summary>
public static class ConfigSchemaCollector
{
    /// <summary>
    /// Generates the schema document for one profile's collected rows.
    /// </summary>
    /// <param name="profile">Selected profile name, echoed into <c>x-cordis.profile</c>.</param>
    /// <param name="collection">Rows and findings from <see cref="CompositionLoader"/> collection.</param>
    /// <param name="resolveConfigType">
    /// Per-row name resolution: returns the registered config type and whether the name is
    /// registered at all. Production callers pass the catalog; tests may vary by row — the
    /// per-tree resolution analog upstream reaches through multiple plugin instances.
    /// </param>
    public static ConfigSchemaResult Generate(
        string profile,
        RowCollection collection,
        Func<CollectedRow, (Type? ConfigType, bool Registered)> resolveConfigType)
    {
        ArgumentException.ThrowIfNullOrEmpty(profile);
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(resolveConfigType);

        var diagnostics = new List<JsonObject>(
            collection.Diagnostics.Select(diagnostic => new JsonObject
            {
                ["level"] = diagnostic.Level,
                ["message"] = diagnostic.Message,
            }));
        var definitions = new JsonObject
        {
            [ConfigTypeProjector.EnvExpressionDefName] = ConfigTypeProjector.EnvExpressionSchema(),
            ["entryMetadata"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Stable row id. The Loader requires every row to declare one; patches target rows by id.",
                    },
                    ["name"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Plugin name resolved through the composition catalog.",
                    },
                    ["config"] = new JsonObject(),
                    ["disabled"] = new JsonObject
                    {
                        ["anyOf"] = new JsonArray(
                            new JsonObject { ["type"] = new JsonArray("boolean", "null") },
                            new JsonObject { ["$ref"] = "#/$defs/envExpression" }),
                        ["description"] = "Boolean, null, or ${ENV} scalar evaluated at load. Other values are rejected.",
                    },
                },
            },
            ["entryList"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["$ref"] = "#/$defs/entry" },
            },
            ["patchList"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["$ref"] = "#/$defs/patch" },
            },
            ["unknownConfig"] = new JsonObject
            {
                ["$comment"] = "No projected config type is available; this is unknown configuration, not a prohibition on fields.",
            },
        };

        var entries = new JsonArray();
        var entryObjects = new List<JsonObject>(collection.Rows.Count);
        var projections = new Dictionary<Type, (string? Definition, bool Partial, bool Error)>();
        var requiredConfigs = new HashSet<string>(StringComparer.Ordinal);
        var names = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var positionOf = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var index = 0; index < collection.Rows.Count; index++)
        {
            var row = collection.Rows[index];
            var path = $"/{index}";
            positionOf[path] = index;
            var entry = new JsonObject { ["path"] = path };
            if (row.Id is not null)
            {
                entry["id"] = row.Id;
            }

            if (row.Name is not null)
            {
                entry["name"] = row.Name;
            }

            string? configRef;
            if (row.State == CollectedRowState.Faulted)
            {
                entry["status"] = "error";
                diagnostics.Add(new JsonObject
                {
                    ["level"] = "error",
                    ["path"] = path,
                    ["message"] = row.Fault ?? "row failed structural parsing",
                });
                configRef = "#/$defs/unknownConfig";
            }
            else
            {
                var (configType, registered) = resolveConfigType(row);
                if (!registered)
                {
                    entry["status"] = "error";
                    diagnostics.Add(new JsonObject
                    {
                        ["level"] = "error",
                        ["path"] = path,
                        ["message"] =
                            $"Unknown plugin '{row.Name}' for row '{row.Id}' (at {row.Source})",
                    });
                    configRef = "#/$defs/unknownConfig";
                }
                else if (configType is null)
                {
                    entry["status"] = "absent";
                    configRef = "#/$defs/unknownConfig";
                }
                else
                {
                    if (!projections.TryGetValue(configType, out var projection))
                    {
                        var definition = $"config{projections.Count}";
                        try
                        {
                            var projected = ConfigTypeProjector.Project(configType, definition);
                            foreach (var (key, value) in projected.Definitions)
                            {
                                definitions[key] = value.DeepClone();
                            }

                            if (!projected.AcceptsMissing)
                            {
                                requiredConfigs.Add($"#/$defs/{definition}");
                            }

                            projection = (definition, projected.Limitations.Count > 0, false);
                            foreach (var limitation in projected.Limitations)
                            {
                                diagnostics.Add(new JsonObject
                                {
                                    ["level"] = "warning",
                                    ["path"] = path,
                                    ["message"] = limitation,
                                });
                            }
                        }
                        catch (Exception failure) when (failure is not OutOfMemoryException)
                        {
                            projection = (null, false, true);
                            diagnostics.Add(new JsonObject
                            {
                                ["level"] = "error",
                                ["path"] = path,
                                ["message"] = failure.Message,
                            });
                        }

                        projections[configType] = projection;
                    }

                    if (projection.Error)
                    {
                        entry["status"] = "error";
                        configRef = "#/$defs/unknownConfig";
                    }
                    else
                    {
                        configRef = $"#/$defs/{projection.Definition}";
                        entry["status"] = projection.Partial ? "partial" : "schema";
                    }
                }
            }

            entry["configRef"] = configRef;
            entries.Add(entry.DeepClone());
            entryObjects.Add(entry);
            if (row.Name is not null)
            {
                if (!names.TryGetValue(row.Name, out var choices))
                {
                    names[row.Name] = choices = new HashSet<string>(StringComparer.Ordinal);
                }

                choices.Add(configRef);
            }
        }

        // dormant：disabled 为 literal true 或 ${ENV} 惰性标记的行视为休眠——loader 不初始化它，
        // 其 config 允许缺席（上游 dormant 同构；longe 行没有 group 字段）。
        var dormant = new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["disabled"] = new JsonObject
                {
                    ["anyOf"] = new JsonArray(
                        new JsonObject { ["const"] = true },
                        new JsonObject { ["$ref"] = "#/$defs/envExpression" }),
                },
            },
            ["required"] = new JsonArray("disabled"),
        };
        var entryRules = new JsonArray();
        foreach (var (name, choices) in names.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            var validated = new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["config"] = new JsonObject
                    {
                        ["anyOf"] = new JsonArray(
                            choices.Select(choice => (JsonNode)new JsonObject { ["$ref"] = choice }).ToArray()),
                    },
                },
            };
            JsonNode then = validated;
            if (choices.All(choice => requiredConfigs.Contains(choice)))
            {
                then = new JsonObject
                {
                    ["if"] = dormant.DeepClone(),
                    ["else"] = new JsonObject
                    {
                        ["properties"] = validated["properties"]!.DeepClone(),
                        ["required"] = new JsonArray("config"),
                    },
                    ["then"] = validated,
                };
            }

            entryRules.Add((JsonNode)new JsonObject
            {
                ["if"] = new JsonObject
                {
                    ["properties"] = new JsonObject { ["name"] = new JsonObject { ["const"] = name } },
                    ["required"] = new JsonArray("name"),
                },
                ["then"] = then,
            });
            if (choices.Count > 1)
            {
                diagnostics.Add(new JsonObject
                {
                    ["level"] = "warning",
                    ["message"] =
                        $"Plugin {JsonValue.Create(name)} has multiple collected schemas; " +
                        "entry validation accepts their union.",
                });
            }
        }

        var entryAllOf = new JsonArray
        {
            (JsonNode)new JsonObject { ["$ref"] = "#/$defs/entryMetadata" },
        };
        foreach (var rule in entryRules)
        {
            entryAllOf.Add(rule?.DeepClone());
        }

        definitions["entry"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("name"),
            ["allOf"] = entryAllOf,
            ["description"] =
                "Loader entry. Keys are bound case-insensitively; plugin-specific config " +
                "validation is available only for the names collected in this profile.",
        };

        // patch 目标索引：有效行按 id 注册；faulted 行与重声明的 id 都使目标失配（上游
        // redeclare → targets.delete 同构——重复 id 在收集期已被诊断标记为不可寻址）。
        var declarations = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in collection.Rows)
        {
            if (row.Id is not null)
            {
                declarations[row.Id] = declarations.GetValueOrDefault(row.Id) + 1;
            }
        }

        var targets = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        for (var index = 0; index < collection.Rows.Count; index++)
        {
            var row = collection.Rows[index];
            if (row.Id is null)
            {
                continue;
            }

            if (row.State == CollectedRowState.Faulted || declarations[row.Id] > 1)
            {
                targets.Remove(row.Id);
                continue;
            }

            targets[row.Id] = entryObjects[index];
        }

        var patchRules = new JsonArray();
        foreach (var (id, target) in targets.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (target["name"] is null)
            {
                continue;
            }

            var configRef = target["configRef"]!.GetValue<string>();
            patchRules.Add((JsonNode)new JsonObject
            {
                ["if"] = new JsonObject
                {
                    ["required"] = new JsonArray("id"),
                    ["properties"] = new JsonObject { ["id"] = new JsonObject { ["const"] = id } },
                    ["allOf"] = new JsonArray(
                        new JsonObject { ["not"] = new JsonObject { ["required"] = new JsonArray("insert") } },
                        new JsonObject
                        {
                            ["anyOf"] = new JsonArray(
                                new JsonObject { ["not"] = new JsonObject { ["required"] = new JsonArray("name") } },
                                new JsonObject
                                {
                                    ["properties"] = new JsonObject
                                    {
                                        ["name"] = new JsonObject
                                        {
                                            ["enum"] = new JsonArray("", target["name"]!.GetValue<string>()),
                                        },
                                    },
                                }),
                        }),
                },
                ["then"] = new JsonObject
                {
                    ["properties"] = new JsonObject
                    {
                        ["config"] = new JsonObject { ["$ref"] = configRef },
                    },
                },
            });
        }

        var patchAllOf = new JsonArray
        {
            (JsonNode)new JsonObject { ["$ref"] = "#/$defs/entryMetadata" },
        };
        foreach (var rule in patchRules)
        {
            patchAllOf.Add(rule?.DeepClone());
        }

        definitions["patch"] = new JsonObject
        {
            ["type"] = "object",
            ["allOf"] = patchAllOf,
            ["properties"] = new JsonObject
            {
                ["insert"] = new JsonObject { ["$ref"] = "#/$defs/entryList" },
                ["replaceName"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Rename the targeted row's plugin name.",
                },
            },
            ["description"] =
                "An insert appends entries. Other patches replace supplied fields; config is " +
                "replaced wholesale, not deep-merged. A truthy name asserts the existing " +
                "plugin name rather than renaming it. Unknown targets and non-insert " +
                "patches without a nonempty id are warned and skipped.",
        };

        var sortedDiagnostics = diagnostics
            .OrderBy(diagnostic =>
                diagnostic["path"]?.GetValue<string>() is { } path && positionOf.TryGetValue(path, out var position)
                    ? position
                    : -1)
            .ToArray();
        var document = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = $"Cordis configuration for profile {profile}",
            ["description"] =
                "Describes the parsed entry-list YAML printed by --dump-config. Use " +
                "$defs.patchList for a profile/home/CLI overlay. ${ENV} markers, config " +
                "binding, plugin startup checks, and sequence-dependent patch targets " +
                "still require runtime validation.",
            ["$comment"] =
                "Bundle, profile, home, and CLI layers apply in that order. A patch config " +
                "replaces the whole config. JSON Schema defaults are annotations from the " +
                "config type's own initializers. Root patch id constraints describe the " +
                "current index, not ids introduced or changed by earlier patches. " +
                "Volatile members bind late; their projected inner schema is annotated " +
                "x-cordis.volatile.",
            ["type"] = "array",
            ["items"] = new JsonObject { ["$ref"] = "#/$defs/entry" },
            ["$defs"] = definitions,
            ["x-cordis"] = new JsonObject
            {
                ["profile"] = profile,
                ["complete"] =
                    !sortedDiagnostics.Any(diagnostic => diagnostic["level"]?.GetValue<string>() == "error")
                    && !entryObjects.Any(entry =>
                        entry["status"]?.GetValue<string>() is "partial" or "unsupported" or "error")
                    && !names.Values.Any(choices => choices.Count > 1),
                ["entries"] = entries,
                ["diagnostics"] = new JsonArray(
                    sortedDiagnostics.Select(diagnostic => (JsonNode)diagnostic.DeepClone()).ToArray()),
                ["patchSchema"] = "#/$defs/patchList",
            },
        };
        return new ConfigSchemaResult(document, sortedDiagnostics);
    }
}
