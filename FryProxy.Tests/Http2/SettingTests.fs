module FryProxy.Tests.Http2.SettingTests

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
    let tc name (bytes: byte array) (expected: Setting voption) =
        TestCaseData(bytes).Returns(expected).SetName(name)

    [ tc "header table size setting" (settingBytes 0x01us 0x01020304u) (ValueSome(Setting.headerTableSize 0x01020304u))
      tc "maximum header list size preserves unsigned value" (settingBytes 0x06us 0x99AABBCCu) (ValueSome(Setting.maxHeaderListSize 0x99AABBCCu))
      tc "unknown setting identifier" (settingBytes 0xFFFFus 0x01020304u) ValueNone
      tc "five-byte setting pair" (Array.create 5 0uy) ValueNone
      tc "seven-byte setting pair" (Array.create 7 0uy) ValueNone ]

[<TestCaseSource(nameof decodeCases)>]
let testDecode (bytes: byte array) =
    Setting.decode (ReadOnlySequence bytes)