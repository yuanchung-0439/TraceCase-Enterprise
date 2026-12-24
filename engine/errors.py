class Rejected(Exception):
    def __init__(self, message, status=409):
        super().__init__(message)
        self.status = status


class Unavailable(Exception):
    """A service the check depends on is down. Never the file's fault, so try again later."""
