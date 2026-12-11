ExtCommands is no longer shipped (0.5.0, 2026-12-01): it ran server commands over HTTP with its own weak checks.
Server commands from the game now go through /client/admin/command with rank checks (CommandsController).
