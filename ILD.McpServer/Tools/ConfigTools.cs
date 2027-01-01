using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// MCP tool that hands an agent everything it needs to author an
/// <c>ild.config.json</c> — its <c>preview</c>, <c>run</c> and <c>checks</c>
/// sections — for a repository being enrolled into
/// ILD — without that agent having the ILD source tree checked out.
///
/// The returned document is the single source of truth for the schema, the
/// supported template tokens, and a working starter config. It is kept honest
/// by <c>WorktreePreviewServiceConfigSchemaTests</c>, which feeds the embedded
/// starter through the real <see cref="ILD.Core.Services.Interfaces.IWorktreePreviewService"/>
/// parser and validator, so this constant cannot silently drift from the code
/// that actually consumes the file.
/// </summary>
[McpServerToolType]
public sealed class ConfigTools
{
    [McpServerTool(Name = "get_preview_config_schema")]
    [Description(
        "Returns the schema, template-token reference, and a working starter for the " +
        "ild.config.json that a repository being enrolled into ILD should ship in its root: " +
        "its 'preview' (live previews), 'run' (a run's toolchains) and 'checks' (the test " +
        "suites ILD runs) sections. Call this before authoring or editing ild.config.json — the response is " +
        "version-matched to the running ILD instance, so you do not need the ILD source. " +
        "The response is a JSON object with: summary, templateTokens, fieldReference, " +
        "schema (JSON Schema), and starter (a ready-to-edit example config).")]
    public string GetPreviewConfigSchema() => SchemaDocument;

    /// <summary>
    /// The canonical schema document. Property names and the required-field rules
    /// here mirror <c>IldWorkspaceConfig</c>, <c>ValidateProfile</c>, <c>ValidateCheck</c>
    /// and, for <c>run</c>, <c>RunToolDetector</c>; the tests exercise the starter.
    /// </summary>
    internal const string SchemaDocument = """
    {
      "configFileName": "ild.config.json",
      "location": "the repository root of the project being enrolled",
      "summary": "ild.config.json declares, in three optional sections, how ILD produces a live preview of a project from an isolated git worktree ('preview'), which toolchains a loop run gets ('run') and which test suites ILD runs for it ('checks'). Each preview profile has install steps (run once to provision the worktree) and long-running services (started for the preview). ILD assigns a free port to each service, binds it, and waits for its healthUrl before considering the preview ready.",
      "howItWorks": [
        "Place the file at the repository root; ILD reads the 'preview', 'run' and 'checks' sections. Each is optional; a live preview needs 'preview'.",
        "The starter shows sections to choose from. Fill in the ones the repository needs and remove every section you do not fill in: the starter's check always fails as it stands, so a copied 'checks' section fails every Check node.",
        "A profile groups 'install' steps and 'services'. 'defaultProfile' selects one when none is requested; if omitted, the first profile is used.",
        "Each service declares a 'port' alias; ILD allocates an actual free port (preferring 'suggestedPort' when free) and exposes it to that service's command/env/healthUrl as ${PORT}.",
        "Reference another service's allocated port with ${PORT:<alias>} to wire services together (e.g. a frontend proxying to the backend).",
        "Commands run under /bin/sh from 'cwd' (relative to the worktree root). Install steps run before any service starts.",
        "A profile's 'afterStart' steps run in order once every service is healthy, on every full start of the preview. Use them for what needs the running app, e.g. seeding it through its own API: \"afterStart\": [{ \"command\": \"./seed.sh http://127.0.0.1:${PORT:backend}\" }]. Starting or restarting a single service does not run them.",
        "A service is ready when an HTTP GET of its resolved 'healthUrl' succeeds, or, for a tcp:// one, when it accepts a connection. Set 'public': true on the user-facing service.",
        "When the ILD instance is configured with a preview proxy base, services are reached on wildcard subdomains — wi-<workItemId> for the single 'public' service, wi-<workItemId>-<serviceName> for any other — and the allocated port is never exposed directly. Mark exactly one service 'public': true; with several, the bare wi-<workItemId> form names none of them and each must be addressed by name. Service names appear in hostnames, so keep them to letters, digits and hyphens. ILD rewrites the Host header to the loopback target so host-checking dev servers work unchanged; set 'rewriteHost': false on a service that must see the browser-facing hostname.",
        "A preview's wi-<workItemId> address differs for every work item. A service another application uses can set 'hostname' (for example \"backend\") and then also answers at <hostname>.<preview proxy base> for browsers and http://<hostname>.preview.ild/ for agents and previews in other runs. The first running service with a name has it across all repositories of the ILD; one started while it is taken runs at its usual address. Calls from a browser need CORS on the service, and a server that passes calls on must send them through the proxy in HTTP_PROXY."
      ],
      "templateTokens": {
        "${WORKTREE}": "Absolute path to the prepared git worktree root.",
        "${STATE_DIR}": "Absolute path to a per-worktree state directory that persists across preview restarts and is deleted with the worktree (a selfContained profile has one of its own, emptied at every full start). Use it for data/scratch that must live outside the repo tree.",
        "${HOST}": "Bind address for services to listen on (0.0.0.0).",
        "${PUBLIC_HOST}": "Externally reachable host used to build public URLs.",
        "${PORT}": "The port ILD allocated to THIS service. Valid only inside that service's own command, env values, and healthUrl.",
        "${PORT:<alias>}": "The port ILD allocated to another service, looked up by its 'port' alias. Use to connect services to each other.",
        "${VOLUME:<name>}": "Absolute path to the folder of a volume the profile declares in 'volumes'; it exists before the first install step runs. Use it for data that a deployment would keep on a persistent volume. With the repository's Keep preview data between runs setting on, the folder is shared by every work item and run of the repository, and only one preview of the repository runs at a time; with it off, each run gets a fresh folder."
      },
      "fieldReference": {
        "preview.defaultProfile": "Optional. Name of the profile to use by default.",
        "preview.profiles": "Required within 'preview'. Map of profile name to { install, services, afterStart, volumes }.",
        "volumes": "Optional. Names of the profile's volumes, letters, digits and '-' only, unique regardless of case. Reference each as ${VOLUME:<name>}; naming an undeclared volume is a config error.",
        "install[].cwd": "Optional. Working directory relative to the worktree root. Defaults to the worktree root.",
        "install[].command": "Required. Shell command run once to provision the worktree (e.g. dependency install).",
        "install[].env": "Optional. Extra environment variables for the step.",
        "afterStart": "Optional. Steps run in order once every service of a full preview start is healthy, e.g. to seed data through the app's own API; the preview counts as started once they have ended. Starting or restarting a single service does not run them, and skipInstall does not skip them. They run on every full start, so unless the profile is selfContained they must cope with data already there. Output is the 'after-start' log.",
        "afterStart[].command": "Required. Shell command, e.g. ./seed.sh http://127.0.0.1:${PORT:backend}. A non-zero exit fails the start.",
        "afterStart[].cwd": "Optional. Working directory relative to the worktree root. Defaults to the worktree root.",
        "afterStart[].env": "Optional. Extra environment variables for the step; values may use template tokens.",
        "services[].name": "Required. Unique (case-insensitive) service name within the profile; it names the service's log file, so it starts with a letter or digit and holds only letters, digits, '.', '_' and '-'.",
        "services[].command": "Required. Shell command that starts the long-running service in the foreground.",
        "services[].cwd": "Optional. Working directory relative to the worktree root.",
        "services[].port": "Required. Port alias; ILD allocates a real free port for it and surfaces it as ${PORT}.",
        "services[].suggestedPort": "Optional but recommended. Preferred port (used when free); must be > 0.",
        "selfContained": "Optional, default false. The profile brings all it needs, its database included: it never gets the repository's preview .env or kept preview data, and its state is empty at every full start. A check's preview must be such a profile.",
        "services[].healthUrl": "Required. URL polled until it responds; marks the service ready. Typically uses ${PORT}. A service that speaks no HTTP (a database) uses tcp://127.0.0.1:${PORT}, ready once it accepts a connection; bind it to ${HOST}.",
        "services[].healthTimeoutSeconds": "Optional, default 300. Seconds to wait for healthUrl to respond (1-3600). A service that exits sooner fails at once with its exit code. Compile in an install step rather than raising this for slow cold builds.",
        "services[].public": "Optional. Set true on the user-facing service whose URL is surfaced to the user.",
        "services[].publicUrl": "Optional. Override for the advertised public URL; may use ${PUBLIC_HOST} and ${PORT}.",
        "services[].rewriteHost": "Optional, default true. When ILD serves previews on wildcard subdomains, it replaces the Host header with the loopback address it forwards to, so host-checking dev servers (Vite, webpack-dev-server, Rails, Django) accept the request. Set false only for a service that must see the browser-facing hostname, and add the preview wildcard to that service's own allowed-hosts list instead.",
        "services[].hostname": "Optional. A fixed preview address for the service: one DNS label (letters, digits, '-'), not starting with 'wi-', unique within the profile regardless of case. Does nothing when the ILD instance has no preview proxy base.",
        "services[].env": "Optional. Environment variables for the service; values may use any template token.",
        "run": "Optional. The toolchains a loop run gets when ILD runs it in a container or pod of its own. Without it ILD finds them: a project's mise.toml or .tool-versions, else package.json (+ .nvmrc), a .NET solution or project (+ global.json), pyproject.toml (+ .python-version), go.mod, Cargo.toml, pom.xml, at the top of the repository or one or two folders down.",
        "run.tools": "Optional. Toolchains as mise names them, a list ([\"node@22\", \"dotnet@10\", \"pnpm@9\"]) or a map ({\"node\": \"22\"}). Each wins over what was found for the same tool.",
        "run.detect": "Optional, default true. false: the run gets only run.tools.",
        "run.ignoreScripts": "Optional, default false. true: tools installed for this repository alone (npm:…, cargo:…) install with their install scripts off. They are always off for the shared toolchains.",
        "checks": "Optional. The repository's test suites by name: a run asks ILD to run them, and ILD keeps each result by the exact contents of the worktree. A name is at most 128 characters, starts with a letter or digit, holds only letters, digits, '.', '_' and '-', and is unique regardless of case.",
        "checks.<name>.preview": "Optional. A preview profile with selfContained: true. ILD starts a throwaway copy of it from the worktree as it is, with ports, state and logs of its own, runs the check and removes the copy. ${PORT:name} in command expands to the copy's port.",
        "checks.<name>.onDemand": "Optional, default false. The check runs only when named; running all checks leaves it out.",
        "checks.<name>.command": "Required. Shell command that runs the suite in the run's worktree and, when 'report' is set, writes the report itself. A check has no install step and a run starts from a fresh checkout, so install dependencies first: <install from the lockfile> && <run the tests>. Prefer an install that reuses what is already there, and call the project's own copy of a tool. The check's own output (reports, temporary files) must be ignored by git: a file git does not ignore that appears while it runs restarts the check.",
        "checks.<name>.cwd": "Optional. Directory the command runs in: a relative path inside the worktree, without '..'. Defaults to the worktree root.",
        "checks.<name>.paths": "Optional. Globs limiting the files that decide whether a stored result is still valid; without them the whole worktree counts. Each is a path without '..', relative to the worktree root, not to the check's cwd: with cwd \"frontend\", write \"frontend/src/**\".",
        "checks.<name>.aliases": "Optional. Command lines typed out of habit that stand for the check, e.g. [\"dotnet test\", \"vp test --run\"]. A run's agent that types one word for word, in the check's cwd, gets the check instead; any other command line runs the real program. An alias naming a shell or interpreter (node, bash, python, …) is not caught.",
        "checks.<name>.report": "Optional. The test report the command writes, which ILD reads into per-test results; needs both 'format' and 'path'.",
        "checks.<name>.report.format": "Required within 'report'. \"junit\" or \"trx\". For TRX from dotnet test: under VSTest use --logger trx; under Microsoft.Testing.Platform (global.json) that is rejected, so use --report-xunit-trx for an xunit.v3 project, or --report-trx with the Microsoft.Testing.Extensions.TrxReport package for other frameworks.",
        "checks.<name>.report.path": "Required within 'report'. A path without '..', relative to the worktree root, not to the check's cwd: with cwd \"frontend\", write \"frontend/test-results.xml\". Only its last segment may hold '*' or '?'."
      },
      "schema": {
        "$schema": "http://json-schema.org/draft-07/schema#",
        "title": "ild.config.json",
        "type": "object",
        "properties": {
          "preview": {
            "type": "object",
            "properties": {
              "defaultProfile": { "type": "string" },
              "profiles": {
                "type": "object",
                "minProperties": 1,
                "additionalProperties": { "$ref": "#/definitions/profile" }
              }
            },
            "required": ["profiles"],
            "additionalProperties": false
          },
          "run": {
            "type": "object",
            "properties": {
              "tools": {
                "oneOf": [
                  { "type": "array", "items": { "type": "string", "pattern": "^[a-z0-9][a-z0-9._-]*(:[a-z0-9@][a-z0-9@._/-]*)?(@[A-Za-z0-9][A-Za-z0-9._+-]*)?$" } },
                  { "type": "object", "additionalProperties": { "type": "string", "pattern": "^[A-Za-z0-9][A-Za-z0-9._+-]*$" } }
                ]
              },
              "detect": { "type": "boolean" },
              "ignoreScripts": { "type": "boolean" }
            },
            "additionalProperties": false
          },
          "checks": {
            "type": "object",
            "propertyNames": { "pattern": "^[A-Za-z0-9][A-Za-z0-9._-]*$", "maxLength": 128 },
            "additionalProperties": { "$ref": "#/definitions/check" }
          }
        },
        "definitions": {
          "profile": {
            "type": "object",
            "properties": {
              "selfContained": { "type": "boolean" },
              "volumes": {
                "type": "array",
                "items": { "type": "string", "pattern": "^[A-Za-z0-9-]+$" }
              },
              "install": { "type": "array", "items": { "$ref": "#/definitions/command" } },
              "afterStart": { "type": "array", "items": { "$ref": "#/definitions/command" } },
              "services": {
                "type": "array",
                "minItems": 1,
                "items": { "$ref": "#/definitions/service" }
              }
            },
            "required": ["services"],
            "additionalProperties": false
          },
          "command": {
            "type": "object",
            "properties": {
              "cwd": { "type": "string" },
              "command": { "type": "string", "minLength": 1 },
              "env": { "type": "object", "additionalProperties": { "type": "string" } }
            },
            "required": ["command"],
            "additionalProperties": false
          },
          "check": {
            "type": "object",
            "properties": {
              "command": { "type": "string", "minLength": 1 },
              "cwd": { "type": "string", "minLength": 1 },
              "paths": { "type": "array", "items": { "type": "string", "minLength": 1 } },
              "aliases": { "type": "array", "items": { "type": "string", "minLength": 1 } },
              "preview": { "type": "string", "minLength": 1 },
              "onDemand": { "type": "boolean" },
              "report": {
                "type": "object",
                "properties": {
                  "format": { "type": "string", "enum": ["junit", "trx"] },
                  "path": { "type": "string", "minLength": 1 }
                },
                "required": ["format", "path"],
                "additionalProperties": false
              }
            },
            "required": ["command"],
            "additionalProperties": false
          },
          "service": {
            "type": "object",
            "properties": {
              "name": { "type": "string", "minLength": 1, "pattern": "^[A-Za-z0-9][A-Za-z0-9._-]*$" },
              "command": { "type": "string", "minLength": 1 },
              "cwd": { "type": "string" },
              "env": { "type": "object", "additionalProperties": { "type": "string" } },
              "port": { "type": "string", "minLength": 1 },
              "suggestedPort": { "type": "integer", "minimum": 1 },
              "healthUrl": { "type": "string", "minLength": 1 },
              "healthTimeoutSeconds": { "type": "integer", "minimum": 1, "maximum": 3600 },
              "public": { "type": "boolean" },
              "publicUrl": { "type": "string" },
              "rewriteHost": { "type": "boolean" },
              "hostname": { "type": "string", "pattern": "^(?![Ww][Ii]-)[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$" }
            },
            "required": ["name", "command", "port", "healthUrl"],
            "additionalProperties": false
          }
        }
      },
      "starter": {
        "preview": {
          "defaultProfile": "app",
          "profiles": {
            "app": {
              "install": [
                { "cwd": ".", "command": "echo 'TODO: replace with your install command, e.g. npm ci or dotnet restore'" }
              ],
              "services": [
                {
                  "name": "backend",
                  "cwd": ".",
                  "command": "echo 'TODO: replace with the command that starts your backend in the foreground'",
                  "port": "backend",
                  "suggestedPort": 5000,
                  "healthUrl": "http://127.0.0.1:${PORT}/health",
                  "env": { "ASPNETCORE_URLS": "http://${HOST}:${PORT}" }
                },
                {
                  "name": "app",
                  "cwd": ".",
                  "command": "echo 'TODO: replace with the command that starts your frontend dev server in the foreground'",
                  "port": "frontend",
                  "suggestedPort": 3000,
                  "healthUrl": "http://127.0.0.1:${PORT}/",
                  "public": true,
                  "env": { "API_PROXY_TARGET": "http://127.0.0.1:${PORT:backend}" }
                }
              ]
            }
          }
        },
        "checks": {
          "unit": {
            "command": "echo 'TODO: replace with the command that installs dependencies, runs your tests and writes the report' && exit 1",
            "report": { "format": "junit", "path": "TestResults/*.xml" }
          }
        }
      }
    }
    """;
}
