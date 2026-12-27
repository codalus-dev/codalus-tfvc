#!/usr/bin/env bash
# Records what Team Explorer Everywhere's tf writes for the commands the plugin runs, into
# tests/Codalus.Tfvc.Tests/Recorded/ (as *-clc.txt), with your names replaced by the fixtures' (Contoso):
#
#   eng/record-tf.sh <collection> <workspace> '<$/server/folder>' 'org=contoso' 'Project=Contoso' 'my-pc=contoso-pc'
#
# Then read every file it wrote before you commit it: no name of yours may stay.
set -euo pipefail
collection=$1 workspace=$2 folder=$3
shift 3
recorded="$(cd "$(dirname "$0")/../tests/Codalus.Tfvc.Tests/Recorded" && pwd)"
tf=${TF:-tf}

record() {
  local name=$1
  shift
  local text
  text=$("$tf" "$@" 2>&1 || true)
  for pair in "${replacements[@]}"; do
    text=${text//"${pair%%=*}"/"${pair#*=}"}
  done
  printf '%s\n' "$text" > "$recorded/$name"
  echo "Recorded $name"
}

replacements=("$@")
record dir-items-clc.txt dir "$folder" "-collection:$collection"
record properties-clc.txt properties "$folder/*" "-collection:$collection" "-workspace:$workspace"
record status-user-clc.txt status "$folder/*" "-collection:$collection" -user:'*' -format:xml
# In the workspace's folder, with a conflict or two in it (get while a pending edit's file has a newer version).
record resolve-preview.txt resolve . -recursive -preview -noprompt
