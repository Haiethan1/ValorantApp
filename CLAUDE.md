@AGENTS.md

## Claude-specific
- Project skills are in `.claude/skills/`.
- Delegate bulk exploration and mechanical edits to Antigravity (user-level `antigravity` skill), but
  tell the agent **not to open any `*.dll.config`** (old build output and release backups may hold secrets).
