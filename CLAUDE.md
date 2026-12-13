@AGENTS.md

## Claude-specific
- Project skills are in `.claude/skills/`.
- Delegate bulk exploration and mechanical edits to Antigravity (user-level `antigravity` skill), but
  tell the agent **not to open `ValorantApp/App.config` or `*.dll.config`** (real secrets locally until #212 deletes them).
