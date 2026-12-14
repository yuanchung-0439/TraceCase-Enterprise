"""One policy for the detector process and the gateway verifier."""


def decision(scores, threshold):
    values = sorted(scores.values(), reverse=True)
    if not values or values[0] < 0.3:
        return False, False
    confirmed = values[0] >= threshold and (len(values) == 1 or values[1] >= 0.3)
    return confirmed, not confirmed
