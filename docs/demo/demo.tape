# Terminal demo for the README. Render with: vhs docs/demo/demo.tape
# Not rendered in CI and not embedded in the README yet. Needs racmem on PATH.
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
Type 'racmem() { command racmem --data-root "$DEMO" --port 7799 "$@"; }' Enter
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

# Register a project, then look it up.
Type "racmem project id register 019341f0-8b3a-7c2e-9d41-5a6b7c8d9e0f --name demo"
Enter
Sleep 2s
Type "racmem project id get --name demo"
Enter
Sleep 2s

# Show the bank state.
Type "racmem doctor"
Enter
Sleep 4s

Hide
Type 'kill %1; rm -rf "$DEMO"' Enter
