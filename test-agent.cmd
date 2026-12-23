@echo off
rem Runs RedStar.Agent's tests, or one subgroup of them.
rem   test-agent.cmd                  every agent test (RedStar.Agent.slnx)
rem   test-agent.cmd Orchestration    one category: Tapes, Context, Runtime, Orchestration, Meetings, Terminal, Configuration, Conventions, Processes, Claude
rem Categories are defined in src\RedStar.UnitTest.Agent\TestCategories.cs.
if "%~1"=="" (
  dotnet test "%~dp0src\RedStar.Agent.slnx" --logger "console;verbosity=minimal"
) else (
  dotnet test "%~dp0src\RedStar.Agent.slnx" --logger "console;verbosity=minimal" --filter "Category=%~1"
)
