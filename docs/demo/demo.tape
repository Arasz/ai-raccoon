# Terminal demo for the README. Render with: vhs docs/demo/demo.tape
# Not rendered in CI and not embedded in the README yet.
Output docs/demo/demo.gif

Set Shell "bash"
Set FontSize 16
Set Width 1000
Set Height 520
Set TypingSpeed 45ms
Set Padding 16

# Install line: typed to show the command, then cleared without running it.
Type "dotnet tool install -g racmem"
Sleep 2s
Ctrl+U
Sleep 500ms

# Activate the bundled embedding engine.
Type "racmem model embedding set local"
Enter
Sleep 6s

# Read decisions for a project back from the bank.
Type "racmem decisions query --project-id demo --query retry"
Enter
Sleep 4s
