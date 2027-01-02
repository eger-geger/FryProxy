module FryProxy.Tests.Extension.MapTests

open FryProxy.Extension
open NUnit.Framework

let private tryFindValueCases =
    let tc (name: string) (map: Map<int, string>) (key: int) (expected: string voption) =
        TestCaseData(map, key).Returns(expected).SetName(name)

    [ tc "missing key in empty map" Map.empty 1 ValueNone

      tc "existing key returns value" (Map.ofList [ 1, "one" ]) 1 (ValueSome "one")

      tc "missing key in populated map" (Map.ofList [ 1, "one" ]) 2 ValueNone ]

[<TestCaseSource(nameof tryFindValueCases)>]
let testTryFindValue (map: Map<int, string>) (key: int) = Map.tryFindValue key map
