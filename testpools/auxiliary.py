#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
# Copyright (c) 2026 The SharpIsoTerm contributors

"""aux_functions.iop, an implement with auxiliary functions, and aux_inputs.iop, a joystick, for the
self-test's auxiliary run (dotnet/AuxiliaryTest.cs checks these ids). The two use the same object
ids on purpose: a function or an input is only known by its working set and its id. MIT.

  python3 testpools/auxiliary.py
"""
import os
from iop import *

FONT = 23000
LATCHING, ANALOGUE, MOMENTARY = 0, 1, 2
CRITICAL, RESTRICTED, SINGLE = 32, 64, 128


def common(p, name, colour):
    p.font(FONT, F12x16)
    p.output_string(11000, 72, 20, FONT, name, options=1)
    p.line_attributes(24000, colour, 3)
    p.rectangle(14000, 24000, 70, 24)


def parts(p, objects, add):
    """objects: (id, label, kind, options); add: the pool's aux_function or aux_input."""
    for i, (oid, label, kind, options) in enumerate(objects):
        p.output_string(11100 + i, 72, 20, FONT, label[:6], options=1)
        p.string_variable(22100 + i, label)
        add(oid, kind, [(14000, 5, 44), (11100 + i, 4, 10)], options)
    p.object_labels(40000, [(oid, 22100 + i) for i, (oid, *_) in enumerate(objects)])


HERE = os.path.dirname(os.path.abspath(__file__))

functions = [
    (31000, "Boom fold", MOMENTARY, 0), (31001, "Rate", ANALOGUE, 0), (31002, "Section 1", MOMENTARY, 0),
    (31003, "Hitch", MOMENTARY, CRITICAL), (31004, "Pump", MOMENTARY, SINGLE), (31005, "Fan", MOMENTARY, RESTRICTED),
]
p = Pool()
p.working_set(0, 1000, [(11000, 4, 10)])
mask = [(11001, 10, 4)]
for i, (oid, *_) in enumerate(functions[:4]):  # the function, and what it is assigned to
    mask += [(33000 + i, 10, 30 + 100 * i), (33100 + i, 110, 30 + 100 * i), (33200 + i, 210, 30 + 100 * i)]
p.data_mask(1000, mask + [(33300, 340, 30)])
common(p, "Sprayr", BLUE)
p.output_string(11001, 460, 20, FONT, "Function, its input, that unit; this one")
for i, (oid, *_) in enumerate(functions[:4]):
    p.aux_designator(33000 + i, 0, oid)
    p.aux_designator(33100 + i, 1, oid)
    p.aux_designator(33200 + i, 3, oid)
p.aux_designator(33300, 2)
parts(p, functions, p.aux_function)
print("aux_functions.iop: %d objects, %d bytes" % p.save(os.path.join(HERE, "aux_functions.iop")))

inputs = [(31000, "Button A", MOMENTARY, 0), (31001, "Stick X", ANALOGUE, 0), (31002, "Button B", MOMENTARY, CRITICAL)]
p = Pool()
p.working_set(0, 1000, [(11000, 4, 10)], selectable=0)
p.data_mask(1000, [(11000, 10, 10)])
common(p, "Stick", RED)
parts(p, inputs, p.aux_input)
print("aux_inputs.iop: %d objects, %d bytes" % p.save(os.path.join(HERE, "aux_inputs.iop")))
