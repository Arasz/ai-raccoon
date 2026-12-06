# Terminal demo for the README. Render with: vhs docs/demo/demo.tape
# Not rendered in CI. Needs racmem on PATH; run from the repository root.
# The hidden block points every command at a scratch bank on port 7799, so the
# render never touches your own bank or the server on port 7721.
Output docs/demo/demo.gif

Set Shell "bash"
Set FontSize 16
Set Width 1000
Set Height 520
Set TypingSpeed 45ms
Set Padding 16

Hide
Type "export DEMO=$(mktemp -d)" Enter
Type "export DEMO_PORT=7799 DEMO_PROJECT=019341f0-8b3a-7c2e-9d41-5a6b7c8d9e0f" Enter
Type 'racmem() { command racmem --data-root "$DEMO" --port 7799 "$@" 2>/dev/null; }' Enter
Type 'agent() { python3 docs/demo/agent.py "$@"; }' Enter
Type 'command racmem --data-root "$DEMO" --port 7799 serve --idle-timeout 0 >/dev/null 2>&1 &' Enter
Sleep 8s
Type "clear" Enter
Show

# The install line is typed to show it, then cleared without running it.
Type "dotnet tool install -g racmem"
Sleep 2s
Ctrl+U
Sleep 500ms

# Activate the bundled embedding engine.
Type "racmem model embedding set local"
Enter
Sleep 6s

Type "racmem project id register $DEMO_PROJECT --name demo"
Enter
Sleep 2s

# What an agent does over MCP: save a fact, then find it by meaning.
Type 'agent remember "Deploys run on Tuesdays; never deploy on Friday."'
Enter
Sleep 2s
Type 'agent remember "The payments service retries failed charges three times."'
Enter
Sleep 3s
Type 'agent ask "when can I ship to production?"'
Enter
Sleep 6s

Hide
Type 'kill %1; rm -rf "$DEMO"' Enter
