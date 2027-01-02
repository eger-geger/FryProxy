# Test Scope & Iteration

- Add tests incrementally, with coverage proportional to the complexity and risk of the change.
- Once the behavior and interface are understood, begin with a small test that exercises the main path, then add cases
  for meaningful boundaries, failure modes, and regressions.
- Keep tests focused on observable behavior and update them when supported behavior or its assumptions change.
- Test through public interfaces by default; inspect server internals only when explicitly asked to verify an internal implementation detail.

# Test Assertions & F# Idioms

- Prefer comparing complete values (such as records, lists, and structs) when that gives a clear check of the contract;
  assert individual properties when they make the intent more precise.
- For discriminated unions and `Result` values, compare directly with the expected case and payload where practical (for
  example, `Ok struct (fields, table)`).
- Prefer direct pipeline assertions (`actual |> should equal <| expected`) over intermediate variables used only to hold
  expected values.
- When an assertion does not fit on a single line, place `|> should equal` on the same line as the actual value,
  then put `<|` on the next line followed by the expected value with indented fields:
  ```f#
  actual |> should equal
  <| { Field1 = value1
       Field2 = value2 }
  ```
  Do not use the alternative format with `|> should` and `equal` on separate lines.
  For short assertions that fit on one line, keep them on a single line.

# Test Design & Architecture

- Choose test structure to fit the behavior. Data-driven tests (such as NUnit's `[<TestCase>]` / `[<TestCaseSource>]`)
  work well for independent inputs to pure functions; use focused tests when setup, mutation, side effects, or event
  order are important.
- Round-trip tests (for example, encode then decode) are useful for paired operations, but can let matching defects
  cancel out. Where useful, supplement them with known examples or independently specified expected results.
- Keep related tests discoverable and organized around the feature or production module; use separate files when that
  improves navigation.
- Avoid redundant cases, but cover distinct behavior classes, boundaries, and relevant failure paths. A representative
  case is enough for equivalent inputs, while combinations that exercise different logic or guard against regressions
  deserve separate coverage.

# Fluent Test Cases

- Prefer inline NUnit `[<TestCase>]` attributes directly on the test when arguments can be expressed as attribute
  values and the test signature accepts them; use `[<TestCaseSource>]` when cases need generated data or richer setup.
- For a pure function with many scenarios, a local `TestCaseData` factory can keep case names, inputs, and expected
  results consistent. Set `TestName` and `ExpectedResult` on generated NUnit cases when those features improve
  readability.
- Name data-driven tests for a single function `test<FunctionName>` (for example, `testFindStream`) so the test maps
  directly to the production function.
- Use small helpers for repeated setup or common outcomes when they leave each case's scenario-specific inputs and
  expectations clear.
- When expected values are `bool`, `option`, `voption`, or `Result`, define two case factories for the outcome variants
  (respectively `true`/`false`, `Some`/`None`, `ValueSome`/`ValueNone`, or `Ok`/`Error`), optionally reusing a shared
  case factory. Prefer concise outcome names such as `yes`/`no`, `some`/`none`, `valueSome`/`valueNone`, or
  `success`/`failure`; use domain-specific names only when they materially improve clarity. Define only the outcome
  factories relevant to the expected-value type used by the cases.
- Keep short cases concise (for example, `tc "case name" input expected`). Format longer cases so the name, inputs, and
  expected result remain easy to distinguish; use parentheses where needed to make grouping clear.
- When a test-case call does not fit on one line, fold its arguments from right to left with `<|`. Keep as many leading
  arguments on the first line as fit, then place each remaining argument on its own continuation line. Separate folded
  cases in a list with a blank line, except that no blank line is needed after the final case. For example:
  ```f#
  tc "case name"
    <| input
    <| expected
  ```
- For long expected byte lists, split the bytes into meaningful segments (for example, header, payload, and padding)
  joined with `@`, and keep continuation lines aligned and readable.
- With NUnit's `ExpectedResult`, return the actual result directly from the `[<TestCaseSource>]` test function so NUnit
  compares it with the expected value. Compare complete results, including option/`voption` and record values, when that
  best expresses the contract.
- Annotate helper parameters when their types are not clear from context, especially in local test-case factories.
- Pass separate test-case arguments separately when that makes cases clearer; avoid tuples used only to route arguments
  through a helper.
- Pass test-case arguments directly to `TestCaseData`; do not explicitly box them or wrap them in a manually created argument array.

# Stateful, Non-Data-Driven Tests

- For stateful transitions, streaming, or event sequences, use focused tests that make each scenario's important actions
  and outcomes visible. Data-driven tests can still be appropriate when the state progression is uniform and remains
  easy to follow.
- Assert intermediate results before using them in later steps when those results are part of the behavior under test;
  avoid helpers that hide meaningful transitions or defer all checks until the end.
- Prefer asserting the actual result and its meaningful payload directly. Keep test-only adapters or projections only
  when they improve clarity without hiding or weakening the contract being checked.
- Use helpers for repeated input construction and setup, not to obscure scenario progression. Prepare state through
  supported APIs where practical rather than editing internal collections directly.
- Name tests concisely and describe the behavior. In F#, readable backtick names are useful; keep local bindings short
  but meaningful, using suffixes for repeated steps when that improves clarity.

# Working with Byte Buffers & Streams

- When a test needs an in-memory implementation of `System.Buffers.IBufferWriter<byte>`, use
  `System.Buffers.ArrayBufferWriter<byte>` unless the scenario requires another implementation.
- Keep mutable buffer writers and streams local to each test unless shared fixture state is intentional and safely reset
  between tests.
