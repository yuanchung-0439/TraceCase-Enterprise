"""Run a fixed Langflow graph in a short-lived process without database credentials."""

import asyncio
import json
import sys

from lfx.components.input_output.text import TextInputComponent
from lfx.components.input_output.text_output import TextOutputComponent
from lfx.components.processing.text_operations import TextOperations
from lfx.graph import Graph
from lfx.io import Output


async def replace(text, find, replacement):
    # TextOperations normally selects its output port in the visual editor.
    TextOperations.outputs = [
        Output(display_name="Text", name="text", method="get_text")
    ]
    source = TextInputComponent().set(input_value=text)
    edit = TextOperations().set(
        text_input=source.text_response,
        operation=[{"name": "Text Replace"}],
        search_pattern=find,
        replacement_text=replacement,
        use_regex=False,
    )
    end = TextOutputComponent().set(input_value=edit.get_text)
    graph = Graph(start=source, end=end)
    run = await graph.arun(inputs=[{"input_value": text}], types=["text"])
    return run[0].outputs[-1].outputs["text"]["message"]


if __name__ == "__main__":
    print(json.dumps(asyncio.run(replace(**json.load(sys.stdin)))))
