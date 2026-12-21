module FryProxy.Tests.Http2.SettingsBodyTests

open System.Buffers
open FryProxy.Http2.Frames
open NUnit.Framework

let private settingBytes (settingType: uint16) (value: uint32) =
    [| byte (settingType >>> 8)
       byte settingType
       byte (value >>> 24)
       byte (value >>> 16)
       byte (value >>> 8)
       byte value |]

let private decodeCases =
    let tc name (bytes: byte array) (expected: SettingsBody voption) =
        TestCaseData(bytes).Returns(expected).SetName(name)

    [ tc "empty payload" [||] (ValueSome { Settings = [] })
      tc "all recognized settings use big-endian values"
      <| Array.concat
          [ settingBytes 0x01us 0x01020304u
            settingBytes 0x02us 1u
            settingBytes 0x03us 0x11223344u
            settingBytes 0x04us 0x55667788u
            settingBytes 0x05us 0x00FFFFFFu
            settingBytes 0x06us 0x99AABBCCu ]
      <| ValueSome
          { Settings =
              [ Setting.headerTableSize 0x01020304u
                Setting.enablePush 1u
                Setting.maxConcurrentStreams 0x11223344u
                Setting.initialWindowSize 0x55667788u
                Setting.maxFrameSize 0x00FFFFFFu
                Setting.maxHeaderListSize 0x99AABBCCu ] }

      tc "unknown setting is ignored" (settingBytes 0xFFFFus 0x01020304u) (ValueSome { Settings = [] })

      tc "unknown setting between recognized settings is ignored"
      <| Array.concat [ settingBytes 0x01us 1u; settingBytes 0xFFFFus 2u; settingBytes 0x06us 3u ]
      <| ValueSome { Settings = [ Setting.headerTableSize 1u; Setting.maxHeaderListSize 3u ] }

      tc "one-byte payload is incomplete" [| 0uy |] ValueNone
      tc "five-byte payload is incomplete" [| 0uy; 0uy; 0uy; 0uy; 0uy |] ValueNone
      tc "seven-byte payload has trailing incomplete setting" [| 0uy; 1uy; 0uy; 0uy; 0uy; 0uy; 0uy |] ValueNone ]

[<TestCaseSource(nameof decodeCases)>]
let testDecode (bytes: byte array) =
    SettingsBody.decode (ReadOnlySequence bytes)
