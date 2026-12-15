"""Run an allowlisted Langflow graph in a short-lived process without database credentials."""

import asyncio
import json
import sys

from lfx.components.input_output.text import TextInputComponent
from lfx.components.input_output.text_output import TextOutputComponent
from lfx.components.processing.text_operations import TextOperations
from lfx.graph import Graph
from lfx.io import Output


async def execute(text, steps):
    # TextOperations normally selects its output port in the visual editor.
    TextOperations.outputs = [
        Output(display_name="Text", name="text", method="get_text")
    ]
    source = TextInputComponent().set(input_value=text)
    port = source.text_response
    for step in steps:
        op = step["op"]
        if op == "replace":
            name = "Text Replace"
            args = dict(
                search_pattern=step["find"],
                replacement_text=step["value"],
                use_regex=False,
            )
        elif op == "append":
            name = "Text Join"
            args = dict(text_input_2=step["value"])
        elif op == "trim":
            name = "Text Strip"
            args = dict(strip_mode="both", strip_characters="")
        elif op in ("uppercase", "lowercase"):
            name = "Case Conversion"
            args = dict(case_type=op)
        else:
            raise ValueError("Unknown operation")
        edit = TextOperations().set(text_input=port, operation=[{"name": name}], **args)
        port = edit.get_text
    end = TextOutputComponent().set(input_value=port)
    graph = Graph(start=source, end=end)
    run = await graph.arun(inputs=[{"input_value": text}], types=["text"])
    return run[0].outputs[-1].outputs["text"]["message"]


if __name__ == "__main__":
    print(json.dumps(asyncio.run(execute(**json.load(sys.stdin)))))
