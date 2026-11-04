# Saved session settings, also edited by the in-game F9 page.
# An explicit session program has its own settings and does not load this file.
playtest_env() {
    if [[ -z "${GWENT_SESSION_PROGRAM:-}" ]]; then
        export GWENT_PLAYTEST_FILE="$1/.runtime/settings/env"
        if [[ -f "$GWENT_PLAYTEST_FILE" ]]; then
            echo "run-local: loading saved settings" >&2
            source "$GWENT_PLAYTEST_FILE"
        fi
    else
        unset GWENT_PLAYTEST_FILE
    fi
}
