module FryProxy.Tests.Http.Fields.ConnectionTests

open FryProxy.Http.Version
open FryProxy.Http.Fields
open NUnit.Framework

let connectionKeepAliveTests =
    [ TestCaseData(HTTP10, None).Returns(false)
      TestCaseData(HTTP11, None).Returns(true)

      TestCaseData(HTTP10, Some Connection.KeepAlive).Returns(true)
      TestCaseData(HTTP11, Some Connection.KeepAlive).Returns(true)

      TestCaseData(HTTP11, Some Connection.Close).Returns(false)
      TestCaseData(HTTP10, Some Connection.Close).Returns(false) ]

[<TestCaseSource(nameof connectionKeepAliveTests)>]
let testConnectionIsReusable ver connField = Connection.isPersistent ver connField
