// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Globalization;
using Netsphere.LinkBenchmarks;
using SimpleCommandLine;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // The names of the scenarios are a part of the result file.

var parserOptions = SimpleParserOptions.Standard with
{
    RequireCommandName = false,
    RejectUnknownOptionNames = true,
};

await SimpleParser.ParseAndExecute([typeof(RunCommand)], args, parserOptions);
