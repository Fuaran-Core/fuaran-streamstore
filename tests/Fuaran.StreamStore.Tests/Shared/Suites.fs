// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The shared case lists, by label: what both hosts run.
module Fuaran.StreamStore.Tests.Suites

open Fuaran.StreamStore.Tests.Check

let shared: (string * Case list) list = [
    "Reply", ReplyTests.cases
    "Store", StoreTests.cases
    "Bound", BoundTests.cases
    "Kit", KitTests.cases
    "Proofs.Oracle", ModelDifferential.cases
    "Proofs.Laws", ModelLaws.cases
]
