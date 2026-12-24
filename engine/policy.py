from pydantic import BaseModel, Field, field_validator

from .screen import normalize


class Policy(BaseModel, extra="forbid", populate_by_name=True):
    """The rules sent with every job. The engine keeps none of its own."""

    revision: int
    terms: list[str] = Field(default_factory=list)
    threshold: float = Field(default=0.90, ge=0.50, le=0.99)
    hold: str = "L5"
    public_prefix: str = Field(default="", alias="publicPrefix")

    @field_validator("terms")
    @classmethod
    def clean(cls, terms):
        # The matcher compares normalized lower-case text.
        return sorted({t for t in (normalize(t).strip().lower() for t in terms) if t})
