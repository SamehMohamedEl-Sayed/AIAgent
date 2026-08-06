# AI agent playbooks

Operational, step-by-step instructions for extending this codebase. Written for
AI coding agents, but equally usable by a human who is new to the project.

## How to use these

1. Read `/CLAUDE.md` first — it holds the layer rules and the known traps.
2. Open the playbook that matches your task and follow it in order. Each one
   ends with a verification section; do not skip it.
3. If no playbook matches, read `05-conventions-and-pitfalls.md` and work from
   the conventions there.

## The playbooks

| # | File | Use when |
| --- | --- | --- |
| 01 | `01-add-new-agent.md` | Adding a new agent type with its own behaviour |
| 02 | `02-add-capability-to-existing-agent.md` | Adding one capability to an agent that already exists |
| 03 | `03-add-ai-provider.md` | Integrating a new model back-end |
| 04 | `04-add-pipeline-middleware.md` | Adding a cross-cutting stage to agent execution |
| 05 | `05-conventions-and-pitfalls.md` | Reference: conventions, test placement, mistakes to avoid |

## Decision guide: what am I actually adding?

Work down this list and stop at the first match. The cheapest option that works
is the right one.

**"I need an agent that answers prompts differently."**
No code. Create a `Custom` agent whose `implementationType` is `GenericAgent` and
declare capabilities as prompt templates in its configuration. See
`01-add-new-agent.md`, "Option A".

**"I need an agent that reads from a database or file."**
Still no code. `GenericAgent` ships with a `QueryDataSource` capability. Attach a
data source to the agent and call it.

**"I need an agent that enforces business rules or calls domain services."**
Write a `BaseAgent` subclass. See `01-add-new-agent.md`, "Option B".

**"I need one more function on an agent that already exists."**
See `02-add-capability-to-existing-agent.md`. This is usually a single method.

**"I need behaviour that applies to *every* agent execution."**
That is a middleware, not an agent. See `04-add-pipeline-middleware.md`.

**"I need a different model vendor."**
If it speaks the OpenAI wire format, it is configuration only. Otherwise see
`03-add-ai-provider.md`.

## Where things live

```text
src/AgentSystem.Domain/Entities/Agents/Agent.cs          stored definition, invariants
src/AgentSystem.Domain/Enums/Enums.cs                    AgentType, AgentState
src/AgentSystem.Application/Agents/BaseAgent.cs          runtime base class
src/AgentSystem.Application/Agents/AgentContext.cs       context, request, result, capability attribute
src/AgentSystem.Application/Agents/AgentRuntime.cs       orchestration
src/AgentSystem.Application/Agents/AgentFactory.cs       definition → runtime instance
src/AgentSystem.Application/Agents/AgentRegistry.cs      live instances, discovery, AgentTypeAttribute
src/AgentSystem.Application/Agents/Pipeline/             the ten middleware stages
src/AgentSystem.Application/Agents/Implementations/      WakalaAgent, CustomerServiceAgent, GenericAgent
src/AgentSystem.Application/DependencyInjection.cs       AddBuiltInAgents, RegisterAgentTypes
src/AgentSystem.SharedKernel/Constants/SystemConstants.cs  permissions, roles
src/AgentSystem.Infrastructure/Persistence/DatabaseSeeder.cs  seeded agents
tests/AgentSystem.Application.Tests/AgentRuntimeTests.cs      TestAgent, the reference pattern
```
