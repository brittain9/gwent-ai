# Set the settings path and load saved options for the standard session.
playtest_env() {
    if [[ -z "${GWENT_SESSION_PROGRAM:-}" ]]; then
        export GWENT_PLAYTEST_FILE="$1/.runtime/playtest/env"
        if [[ -f "$GWENT_PLAYTEST_FILE" ]]; then
            echo "Loaded saved game settings." >&2
            source "$GWENT_PLAYTEST_FILE"
        fi
    else
        unset GWENT_PLAYTEST_FILE
    fi
}
