"""Detect another build replacing the binaries used to score a mutation."""

import hashlib
import os


ARTEFACT_CHANGED = "CHANGED UNDER THIS RUN -- %s: %s after this run's last build, %s now; another build replaced it"


def artifact_sha256(path):
    with open(path, "rb") as handle:
        return hashlib.sha256(handle.read()).hexdigest().upper()


def os_error_text(error):
    return "%s: %s" % (type(error).__name__, error.strerror or error)


def artefact_state(path):
    try:
        return artifact_sha256(path)[:16] if os.path.isfile(path) else "absent"
    except OSError as error:
        return "unreadable (%s)" % os_error_text(error)


class ArtefactWatch:
    def __init__(self, paths):
        self.paths = list(paths)
        self.expected = {}
        self.stopped = False

    def snapshot(self, paths=None):
        """Accept the current bytes of the outputs this build owns."""
        if paths is None:
            paths = self.paths
        for path in paths:
            self.expected[path] = artefact_state(path)

    def changed(self):
        differences = []
        for path in self.paths:
            now = artefact_state(path)
            if now != self.expected.get(path):
                differences.append(ARTEFACT_CHANGED % (path, self.expected.get(path), now))
        return differences

    def unchanged(self, stage):
        if not self.stopped:
            differences = self.changed()
            if differences:
                print("NOT GRADED: " + stage)
                for line in differences:
                    print(line)
                self.stopped = True
        return not self.stopped
