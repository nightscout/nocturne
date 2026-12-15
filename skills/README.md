# Nocturne agent skills

Skills for AI agents that help people run and use Nocturne, in the open
[Agent Skills](https://agentskills.io/specification) format. Each folder holds one skill: a
single `SKILL.md` whose `name` matches the folder.

The docs site publishes them, so no one has to install them:

- `https://getnocturne.dev/.well-known/agent-skills/index.json`: the discovery index
  ([Agent Skills Discovery RFC](https://github.com/cloudflare/agent-skills-discovery-rfc) v0.2.0)
- `https://getnocturne.dev/.well-known/agent-skills/<name>/SKILL.md`: each skill
- `https://getnocturne.dev/skills/<name>.zip`: each skill as a ZIP for upload to claude.ai
- `https://getnocturne.dev/docs/ai-skills`: how to use them in Claude, Codex and other agents

The portal builds these from this folder (`src/Web/packages/portal/src/lib/skills/`).
`skills.test.ts` there checks every skill against the specification. A skill is one file:
the discovery index serves `SKILL.md` alone, so put longer material on the docs site and link
to it.

Keep each skill accurate to the code and the docs it links to. Write for a careful agent: the
facts and steps it cannot find by itself, the rules it must keep (no secrets in chat, no medical
advice), and links to the docs page for the rest.
