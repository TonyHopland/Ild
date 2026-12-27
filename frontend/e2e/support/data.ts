import { makeAgent } from "../../src/test-fixtures/aiAgents";
import { graph as runGraph } from "../../src/test-fixtures/runs";
import { NodeType, type ChatMessage, type ChatSession, type LoopTemplate } from "../../src/types";

export const repository = {
  id: "repo-1",
  name: "ild-web",
  remoteProviderId: "provider-1",
  cloneUrl: "https://git.example.com/example/ild-web.git",
  defaultBranch: "main",
  defaultIntakeStatus: "Backlog",
  createdAt: "2026-01-01T00:00:00Z",
};

export const aiProvider = {
  id: "ai-1",
  name: "Example provider",
  type: "claude-code",
  baseUrl: "https://ai.example.com",
  apiKey: "",
  model: "example-model",
  settings: '{"model":"example-model"}',
  parallelism: 1,
  createdAt: "2026-01-01T00:00:00Z",
};

export const aiAgent = makeAgent({
  id: aiProvider.id,
  name: aiProvider.name,
  effectiveModel: aiProvider.model,
  isDefault: true,
});

function loop(id: string, name: string, of: Pick<LoopTemplate, "nodes" | "edges">): LoopTemplate {
  return {
    id,
    name,
    description: `The ${name.toLowerCase()}`,
    version: 3,
    recoveryPolicy: "AutoResume" as LoopTemplate["recoveryPolicy"],
    // A copy: a test changes the nodes it is given, and the graph passed in outlives it.
    ...structuredClone({ nodes: of.nodes, edges: of.edges }),
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
    isArchived: false,
  };
}

export const loops = () => [
  loop("tmpl-1", "Feature loop", runGraph),
  loop("tmpl-2", "Docs loop", {
    nodes: [
      { id: "start", type: NodeType.Start, label: "Start", config: {} },
      { id: "cleanup", type: NodeType.Cleanup, label: "Cleanup", config: {} },
    ],
    edges: [],
  }),
];

export const chatMessage = (sequence: number, content: string): ChatMessage => ({
  id: `message-${sequence}`,
  role: sequence % 2 ? "user" : "assistant",
  content,
  interrupted: false,
  sequence,
  createdAt: new Date(Date.UTC(2026, 0, 1, 10, sequence)).toISOString(),
});

export const chatSession = (): ChatSession => ({
  id: "chat-1",
  name: "Release notes",
  aiProviderId: aiProvider.id,
  providerType: aiProvider.type,
  tools: [],
  createdAt: "2026-01-01T10:00:00Z",
  messages: Array.from({ length: 30 }, (_, i) =>
    chatMessage(i + 1, `Message ${i + 1} about the release.`),
  ),
  activeTurnId: null,
});
