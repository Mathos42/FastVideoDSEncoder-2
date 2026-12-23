using System;
using System.Runtime.Intrinsics.X86;
using CommandLine;
using CommandLine.Text;

namespace Gericom.FastVideoDSEncoder
{
    internal class Program
    {
        private class Options
        {
            [Option('j', HelpText = "Number of concurrent jobs (default: cpu threads / 1.5)", MetaValue = "jobs")]
            public int? Jobs { get; set; }

            [Value(0, Required = true, MetaName = "input", HelpText = "Input video file")]
            public string Input { get; set; }

            [Value(1, Required = true, MetaName = "output", HelpText = "Output video file")]
            public string Output { get; set; }
        }

        static int Main(string[] args)
        {
            Console.WriteLine("FastVideoDS Encoder  original version by Gericom – Modified by Mathos");

            if (!Avx2.IsSupported)
            {
                Console.WriteLine();
                Console.WriteLine("This encoder requires a cpu with support for AVX2 instructions");
                return 1;
            }

            var parser = new Parser(with =>
            {
                with.HelpWriter  = null;
                with.AutoVersion = false;
                with.AutoHelp    = true;
            });

            var parserResult = parser.ParseArguments<Options>(args);
            int exitCode = 0;

            parserResult.WithParsed(opt =>
            {
                int jobs = opt.Jobs ?? Math.Max(1, (int)Math.Round(Environment.ProcessorCount / 1.5));
                if (jobs < 1)
                {
                    Console.Error.WriteLine($"Invalid job count ({jobs}). The -j value must be at least 1.");
                    exitCode = 1;
                    return;
                }

                try
                {
                    Console.WriteLine();
                    FvEncoder.Encode(opt.Input, opt.Output, jobs);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine();
                    Console.Error.WriteLine($"Error: {ex.Message}");
                    exitCode = 1;
                }
            });

            parserResult.WithNotParsed(errs =>
            {
                var helpText = HelpText.AutoBuild(parserResult, h =>
                {
                    h.AdditionalNewLineAfterOption = false;
                    h.Heading                      = "";
                    h.Copyright                    = "";
                    h.AutoVersion                  = false;
                    h.AutoHelp                     = false;
                    h.AddPreOptionsLine("Usage: FastVideoDSEncoder [-j jobs] input output.fv");

                    return h;
                });

                Console.WriteLine(helpText);
                exitCode = 1;
            });

            return exitCode;
        }
    }
}
