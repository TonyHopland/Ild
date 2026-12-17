#!/bin/bash
set -e

echo "Installing OpenCode for user $_REMOTE_USER..."

# Run the installer as the primary user
su - $_REMOTE_USER -c "npm install -g @opencode/cli"

echo "OpenCode installed successfully"
