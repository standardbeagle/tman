#!/usr/bin/env bash
# install.sh over an installed tman while a run of it is under way: a release that has `tman swap`, one from before it, and one that does not
# work. Nothing is downloaded (a stand-in curl hands out the files given here) and everything is in a throwaway folder.
#   OLD=<published tman> NEW=<this build> tests/CrossVersion/installer.sh      exit 0: passed, 1: a check failed, 4: invalid
set -u
root=$(cd "$(dirname "$0")/../.." && pwd)
OLD=$(realpath "${OLD:?the older tman}"); NEW=$(realpath "${NEW:?the newer tman}")
dir=$(mktemp -d)
trap 'rm -rf -- "$dir"' EXIT
export TMAN_HOME=$dir/home TMAN_INSTALL_DIR=$dir/bin TMAN_HOST_LOAD=off TMAN_VERSION=v0.0.0
unset TMAN_RUN_ID
failed=0
check() { if [ "$1" = "$2" ]; then echo "PASS: $3"; else echo "FAIL: $3: '$1', not '$2'"; failed=1; fi; }
mkdir -p "$dir/fake" "$dir/release"
cat > "$dir/fake/curl" <<EOF
#!/bin/sh
while [ \$# -gt 0 ]; do [ "\$1" = -o ] && exec tar -czf "\$2" -C "$dir/release" tman; shift; done
exit 22
EOF
chmod +x "$dir/fake/curl"
install_() { cp "$1" "$dir/release/tman" && chmod +x "$dir/release/tman" && PATH=$dir/fake:$PATH sh "$root/install.sh" > "$dir/said" 2>&1; }
version() { "$dir/bin/tman" --version; }

install_ "$OLD" || { cat "$dir/said"; echo "invalid: the first install failed"; exit 4; }
check "$(version)" "$("$OLD" --version)" "a first install"
printf '#!/bin/sh\nexit 1\n' > "$dir/dead"
install_ "$dir/dead"; [ $? -ne 0 ]; check $? 0 "a release that does not run is refused, whatever the installed one can do"
check "$(version)" "$("$OLD" --version)" "the installed one is still there"
"$dir/bin/tman" run --no-queue --name across -- sh -c "sleep 20; echo ran > '$dir/ran'" > "$dir/across" 2>&1 & across=$!
for _ in $(seq 50); do "$dir/bin/tman" list | grep -q across && break; sleep 0.2; done
"$dir/bin/tman" list | grep -q across || { echo "invalid: the run did not start"; exit 4; }

install_ "$NEW"; check $? 0 "an install over a running tman"
check "$(version)" "$("$NEW" --version)" "the new one is in place"
printf '#!/bin/sh\necho "tman 0.99.0"\n' > "$dir/broken"
install_ "$dir/broken"; [ $? -ne 0 ]; check $? 0 "a release that does not work is refused"
check "$(version)" "$("$NEW" --version)" "the one before it is back"
install_ "$OLD"; check $? 0 "a release from before tman swap, put in place by the installed one"
check "$(version)" "$("$OLD" --version)" "the older one is in place"
[ -f "$dir/ran" ] && { echo "invalid: the run ended before the installs did"; exit 4; }
wait $across; check $? 0 "the run that was under way ended by itself"
check "$(cat "$dir/ran" 2>/dev/null)" ran "and did its work"
[ $failed = 0 ] || cat "$dir/said" "$dir/across"
exit $failed
