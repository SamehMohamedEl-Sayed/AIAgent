# Contributing

Thank you for your interest in AgentSystem. Bug reports, ideas and pull requests
are welcome.

## Before you start

- For a bug, open an issue with the steps to reproduce it, what you expected and
  what happened.
- For a larger change, open an issue first so we can agree on the approach.
- For a security problem, do not open an issue. Follow [SECURITY.md](SECURITY.md).

## Set up

You need the .NET 10 SDK. No containers are required.

```bash
dotnet build AgentSystem.sln
dotnet test
```

## Make a change

1. Create a branch from `main`.
2. Read the [conventions and pitfalls](docs/ai-playbooks/05-conventions-and-pitfalls.md).
   The [playbooks](docs/ai-playbooks/README.md) give step-by-step recipes for adding
   an agent, a capability, an AI provider or a pipeline stage.
3. Keep the dependency rule: `SharedKernel ← Domain ← Application ← Infrastructure ← API`.
4. Add a test at the right layer for any new behaviour.
5. Update `docs/source` if a public contract changes.

## Pull request checklist

- [ ] The solution builds and all tests pass.
- [ ] New behaviour has a test.
- [ ] No secret, key or connection string was added.
- [ ] The description says what changed and why.
