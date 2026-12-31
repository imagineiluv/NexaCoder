using System;
using System.Collections.Generic;
using System.Linq;

namespace NexaCoder.Core.Tools
{
    /// <summary>
    /// Counts what goes wrong, and what is repaired, while the agent works: edits that did not match, tool calls written as
    /// text, bad arguments, nudges, blocked repeats, fix rounds, pruning. "nexacoder eval" writes the counts into its
    /// report, so a change to NexaCoder or another model can be judged by more than the pass rate.
    /// </summary>
    public sealed class AgentStats
    {
        /// <summary>Followed by the name of the strategy that found old_string, e.g. "edit.match.exact".</summary>
        public const string EditMatchPrefix = "edit.match.";
        public const string EditNotFound = "edit.notFound";
        public const string EditAmbiguous = "edit.ambiguous";

        /// <summary>Refused: the file would be as it is.</summary>
        public const string EditUnchanged = "edit.unchanged";

        /// <summary>One of those after the final review, answered with what the review found and is still there.</summary>
        public const string EditUnchangedStillFound = "edit.unchangedStillFound";

        /// <summary>A reply with such a change was dropped and another one asked for; and that one did something else.</summary>
        public const string EditAskedAgain = "edit.askedAgain";
        public const string EditAskedAgainOther = "edit.askedAgainOther";

        /// <summary>One of those, where the text of the model says that a member is added.</summary>
        public const string EditNothingAdded = "edit.nothingAdded";

        /// <summary>One of those, where the text of the model names code that the edit does not have.</summary>
        public const string EditNotAsSaid = "edit.notAsSaid";

        /// <summary>The same lines were read a third time or more, and nothing was changed in between; the result says so.</summary>
        public const string ReadAgain = "read.again";

        /// <summary>The same search was asked for a third time or more, and nothing was changed in between: not made.</summary>
        public const string SearchAgain = "search.again";

        /// <summary>Only the tools that change code were offered, because the model went on to read the same lines; a call to another one was refused.</summary>
        public const string ChangeForced = "calls.changeForced";

        /// <summary>The place of the first change for a bug was put to the vote; and another answer than the first was taken.</summary>
        public const string EditVoted = "edit.voted";
        public const string EditVotedOther = "edit.votedOther";

        /// <summary>That vote had no majority: nothing was changed, and the model was told to read more code first.</summary>
        public const string EditUndecided = "edit.undecided";

        /// <summary>Made, but only comments or layout of a C# file changed; the model was told so.</summary>
        public const string EditOnlyComments = "edit.onlyComments";

        /// <summary>The same edit as before: old_string is gone, new_string is in the file.</summary>
        public const string EditAlreadyMade = "edit.alreadyMade";

        /// <summary>old_string was in another file than the one the edit named, and the model was told which.</summary>
        public const string EditOtherFile = "edit.otherFile";

        /// <summary>Refused: a placeholder comment ("// ... existing code ...") instead of code.</summary>
        public const string EditElided = "edit.elided";

        /// <summary>Refused until confirmed: members or many lines would disappear.</summary>
        public const string EditWouldDelete = "edit.wouldDelete";

        /// <summary>Refused once: a member would disappear that another file uses.</summary>
        public const string EditStillUsed = "edit.stillUsed";

        /// <summary>Refused once: a method would no longer take what other files give it, and the request does not speak of parameters.</summary>
        public const string EditOtherParameters = "edit.otherParameters";

        /// <summary>Refused once: a new member would take the place of another one, and the request does not ask for that.</summary>
        public const string EditOverwritten = "edit.overwritten";

        /// <summary>Refused: the change would add C# syntax errors.</summary>
        public const string EditBrokenSyntax = "edit.brokenSyntax";

        /// <summary>A window was written without the fields of its controls, and got them.</summary>
        public const string EditControlsDeclared = "edit.controlsDeclared";

        /// <summary>A parameter of the constructor was used in another method, and got a field.</summary>
        public const string EditParametersKept = "edit.parametersKept";

        /// <summary>A new control was used in InitializeComponent and nothing made it, or put it on the window: the lines were added.</summary>
        public const string EditControlsMade = "edit.controlsMade";

        /// <summary>An edit wrote a line once more that makes a control or puts it on the window: it was left out.</summary>
        public const string EditControlsTwice = "edit.controlsTwice";

        /// <summary>A file was written without a namespace, and got the one of its folder.</summary>
        public const string EditNamespace = "edit.namespace";

        /// <summary>replace_symbol got more than the declaration, and took only what belongs there.</summary>
        public const string EditUnwrapped = "edit.unwrapped";

        /// <summary>The in-memory compilation found errors that an edit added.</summary>
        public const string EditCompileErrors = "edit.compileErrors";

        /// <summary>An edit makes a number of a text only to make a text of it again.</summary>
        public const string EditTextAsNumber = "edit.textAsNumber";

        /// <summary>An edit casts an interface back to the class that it was made for.</summary>
        public const string EditCastBack = "edit.castBack";

        /// <summary>An edit tells that a property changed, with the name of the method or constructor it is written in.</summary>
        public const string EditRaisedName = "edit.raisedName";

        /// <summary>A new file that was refused for its syntax errors was created by an edit of the text that was kept.</summary>
        public const string EditRefusedFile = "edit.refusedFile";

        /// <summary>Three quotes in new C# code were written as the string with a quote that was meant.</summary>
        public const string EditQuotes = "edit.quotes";

        /// <summary>DataBoundItem of a grid that has no DataSource was named in the result of the edit.</summary>
        public const string EditUnboundRow = "edit.unboundRow";

        /// <summary>A decimal written with a number of digits that the request does not ask for was named in the result of the edit.</summary>
        public const string EditDigits = "edit.digits";

        /// <summary>New code with nothing but a comment in it was named in the result of the edit.</summary>
        public const string EditEmptyBody = "edit.emptyBody";

        /// <summary>A property element of XAML without a value, which the build refuses, was named in the result of the edit.</summary>
        public const string EditXamlEmpty = "edit.xamlEmpty";

        /// <summary>A XAML element that takes one element got a second one, and the result of the edit said what to do.</summary>
        public const string EditXamlChildren = "edit.xamlChildren";

        /// <summary>A xmlns declaration that was missing or wrong in a XAML file was put right.</summary>
        public const string EditXamlSpaces = "edit.xamlSpaces";

        /// <summary>An edit writes an object as text that has no text of its own: "Shop.Customer".</summary>
        public const string EditObjectAsText = "edit.objectAsText";

        /// <summary>A request makes a type independent of the language of the PC, and lines of it are left out.</summary>
        public const string EditCultureLeft = "edit.cultureLeft";

        /// <summary>A change of a statement that sets a property, for a bug, while the model had not read another place that sets it: the result names it.</summary>
        public const string EditSetElsewhere = "edit.setElsewhere";

        /// <summary>old_string and new_string had the same line, the file has another one there; that one stayed, and the rest of the edit was made.</summary>
        public const string EditFileLines = "edit.fileLines";

        /// <summary>An edit of InitializeComponent whose old_string is not in the file only set properties or the like; these were written.</summary>
        public const string EditDesignerLines = "edit.designerLines";

        /// <summary>The closing lines at the end of old_string that new_string left out were kept, for the code is not valid without them.</summary>
        public const string EditClosingKept = "edit.closingKept";

        /// <summary>Asked to add tests, the model wrote one over another; the old one stayed, and the new one was put after it.</summary>
        public const string EditTestKept = "edit.testKept";

        /// <summary>old_string and new_string were the same whole member, the one in the file was another that did not compile, and it was replaced.</summary>
        public const string EditSentTwice = "edit.sentTwice";

        /// <summary>A compile error is in a member that this request added, that nothing uses and that the request does not speak of.</summary>
        public const string EditUnasked = "edit.unasked";

        /// <summary>The model went on looking at files after its change had passed the tests, and the result of a look said so.</summary>
        public const string ReadAfterCheck = "read.afterCheck";

        /// <summary>The model went on looking at files after a change that nothing had built, and the result of a look said so.</summary>
        public const string ReadBeforeCheck = "read.beforeCheck";

        /// <summary>A change of a file that was not read was refused, and the refusal showed the file.</summary>
        public const string EditShownFirst = "edit.shownFirst";

        /// <summary>An edit made no new compile error, and those of an earlier edit, or those that the last build named, are still in the file.</summary>
        public const string EditStillErrors = "edit.stillErrors";

        /// <summary>A failed build came with what to do about one of its errors.</summary>
        public const string BuildHint = "build.hint";

        /// <summary>A command that built the program failed, and the build tool would do it in another way.</summary>
        public const string CommandBuild = "command.build";

        /// <summary>A new interface has members that the class it is named after has in another form.</summary>
        public const string EditNewInterface = "edit.newInterface";

        /// <summary>An edit that only adds using directives the file does not need.</summary>
        public const string EditNeedlessUsing = "edit.needlessUsing";

        /// <summary>replace_symbol with a member that the type did not have: it was added.</summary>
        public const string EditMemberAdded = "edit.memberAdded";

        /// <summary>A symbol asked for in one file was read from the file that declares it.</summary>
        public const string ReadElsewhere = "read.elsewhere";

        /// <summary>Using directives added to an edit.</summary>
        public const string EditUsingAdded = "edit.usingAdded";

        /// <summary>A new .cs file was added to the classic project file it belongs to.</summary>
        public const string EditAddedToProject = "edit.addedToProject";

        /// <summary>A change of a project file listed files that do not exist: their items were left out (agent.autoAddToProject).</summary>
        public const string EditNoSuchFile = "edit.noSuchFile";

        /// <summary>Refused: the request limits its changes to other files.</summary>
        public const string EditOutsideRequest = "edit.outsideRequest";

        /// <summary>The place of the change was not put to the vote: the request names the one file it can be in.</summary>
        public const string EditVoteExplicitFile = "edit.voteExplicitFile";

        /// <summary>See RepairEvidence: all tests passed after the repair, a change that broke them was taken back, a call was refused.</summary>
        public const string RepairVerified = "repair.verified";
        public const string RepairRestored = "repair.restored";
        public const string RepairRefused = "repair.refused";

        /// <summary>Edits that made a failing build worse were taken back.</summary>
        public const string EditReverted = "edit.reverted";
        /// <summary>Tests nobody asked for did not compile at the end of a request: their files were put back.</summary>
        public const string TestsPutBack = "tests.putBack";
        public const string CallsFromText = "calls.fromText";
        public const string CallsBadJson = "calls.badJson";

        /// <summary>A call longer than a reply may be; the model is asked for a shorter one.</summary>
        public const string CallsCutOff = "calls.cutOff";
        public const string CallsMissingArgument = "calls.missingArgument";
        public const string CallsUnknownTool = "calls.unknownTool";

        /// <summary>A tool or argument name that was a little off and was put right; an argument the tool does not have.</summary>
        public const string CallsNameFixed = "calls.nameFixed";
        public const string CallsArgumentsFixed = "calls.argumentsFixed";
        public const string CallsUnknownArgument = "calls.unknownArgument";

        /// <summary>The code for a call that was not valid JSON was asked for as a block of text, and the call made from it.</summary>
        public const string CallsCodeAsText = "calls.codeAsText";

        /// <summary>Quotes inside a text of the arguments were not escaped, and could be put right.</summary>
        public const string CallsQuotesFixed = "calls.quotesFixed";

        /// <summary>Followed by what was put right, e.g. "calls.fixed.read: file_path as path".</summary>
        public const string CallsFixedPrefix = "calls.fixed.";

        /// <summary>The same unknown tool was called again, so the next reply was made to call the one that was meant.</summary>
        public const string CallsToolForced = "calls.toolForced";
        public const string CallsRepeatBlocked = "calls.repeatBlocked";

        /// <summary>An edit brought a file back, not for the first time, to what it was after an earlier edit of the request.</summary>
        public const string EditsBackAndForth = "edits.backAndForth";

        /// <summary>A new test failed, and worked out again it was the value it expected that was wrong (agent.testVotes).</summary>
        public const string TestValueWrong = "test.valueWrong";

        /// <summary>A new test failed, and most answers were the value it expected: nothing was said (agent.testVotes).</summary>
        public const string TestValueKept = "test.valueKept";

        /// <summary>A new test failed, and most answers were neither the value it expected nor what came out: nothing was said (agent.testVotes).</summary>
        public const string TestValueOther = "test.valueOther";

        /// <summary>The braces at the end of a C# file were one too few or too many, and the edit was made with them put right.</summary>
        public const string EditBraces = "edit.braces";

        /// <summary>An edit of a XAML file has a binding or a resource that leads nowhere, and its result said so.</summary>
        public const string EditXamlNames = "edit.xamlNames";

        /// <summary>The review before the end found such names, or bindings to a property that the change took away.</summary>
        public const string ReviewXamlNames = "review.xamlNames";

        /// <summary>A control of a Windows Forms window is declared and never made, is not on the window, or its event leads nowhere, and the result of an edit said so.</summary>
        public const string EditDesigner = "edit.designer";

        /// <summary>The same in the result of a build or of tests.</summary>
        public const string BuildDesigner = "build.designer";

        /// <summary>The same in the review before the end.</summary>
        public const string ReviewDesigner = "review.designer";

        /// <summary>An edit put a number of the request on the wrong side ("5 or more" and "> 5"), and its result said so.</summary>
        public const string EditWrongLimit = "edit.wrongLimit";
        public const string NudgeTodos = "nudge.todos";
        public const string NudgeAnnounced = "nudge.announced";

        /// <summary>The last call to look something up failed, and the model asked the user instead of correcting the call.</summary>
        public const string NudgeCallFailed = "nudge.callFailed";

        /// <summary>Answered about code the request names without having looked at anything.</summary>
        public const string NudgeUnseen = "nudge.unseen";

        /// <summary>The request says to change code, and the answer only showed the change; the model was told to make it.</summary>
        public const string NudgeNotMade = "nudge.notMade";

        /// <summary>The request says to change code, and the answer says that nothing has to be changed; the model was told to look at the case again.</summary>
        public const string NudgeNothingWrong = "nudge.nothingWrong";

        /// <summary>The model finished with tests that it wrote or changed and never ran; it was told to run them.</summary>
        public const string NudgeTestsNotRun = "nudge.testsNotRun";

        /// <summary>The model wanted to end with fewer new tests than the request names things to check.</summary>
        public const string NudgeFewTests = "nudge.fewTests";

        /// <summary>The model wanted to end after a change that followed a failed test run, without another run.</summary>
        public const string NudgeTestsAgain = "nudge.testsAgain";

        /// <summary>The answer came right after a failed test run, with nothing changed since; the model was told to look at it again.</summary>
        public const string NudgeTestsFail = "nudge.testsFail";

        /// <summary>The model finished, and the files it changed do not build.</summary>
        public const string NudgeBuildFails = "nudge.buildFails";

        /// <summary>A search in the last quarter of the steps, with nothing changed yet (see StepBudget).</summary>
        public const string CallsSearchStopped = "calls.searchStopped";

        /// <summary>Told that many steps are gone without the change, or that few are left (see StepBudget).</summary>
        public const string NudgeSteps = "nudge.steps";

        /// <summary>The model was stuck: its changes were taken back, and the request began again.</summary>
        public const string RequestStartedAgain = "request.startedAgain";
        public const string AnswerEmpty = "answer.empty";

        /// <summary>The answer or tool call was found in the reasoning.</summary>
        public const string AnswerFromReasoning = "answer.fromReasoning";
        public const string AnswerCutOff = "answer.cutOff";

        /// <summary>The answer was stopped because it only repeated itself (see RepeatedText).</summary>
        public const string AnswerRepeated = "answer.repeated";

        /// <summary>The answer said that something is missing that is there, and went back to the model.</summary>
        public const string AnswerMissingClaim = "answer.missingClaim";

        /// <summary>The answer told about classes whose code the model had not seen, and went back to it.</summary>
        public const string AnswerUnread = "answer.unread";

        /// <summary>The answer named something that is nowhere in the code, or a method nothing calls, and the user was told.</summary>
        public const string AnswerNames = "answer.names";
        public const string CheckFixRounds = "check.fixRounds";

        /// <summary>A test the request did not change failed, and the result named the lines the request took out of the code it tests.</summary>
        public const string TestTookOut = "test.tookOut";

        /// <summary>The automatic check ran the tests that use the changed code (build.relatedTests).</summary>
        public const string CheckRelated = "check.related";

        /// <summary>They failed, and that went back to the model.</summary>
        public const string CheckRelatedFailed = "check.relatedFailed";

        /// <summary>The request named code that was found and pointed out to the model.</summary>
        public const string RequestLocated = "request.located";

        /// <summary>A request to explain code went with how this code is connected, followed by NexaCoder.</summary>
        public const string RequestFlow = "request.flow";

        /// <summary>Parts of that code which had no room in the context and were read for notes first.</summary>
        public const string RequestFlowParts = "request.flowParts";

        /// <summary>A question was answered from the code that went with it, as the context window had no room to read more.</summary>
        public const string AnswerFromNote = "answer.fromNote";

        /// <summary>A result of a round with several calls was held back, because it would have pushed out the others in a small window.</summary>
        public const string ResultNotShown = "result.notShown";

        /// <summary>A question was answered after a small context window had lost what was read again and again.</summary>
        public const string AnswerReadEnough = "answer.readEnough";

        /// <summary>The two projects a request compares went with it, compared by NexaCoder.</summary>
        public const string RequestCompared = "request.compared";

        /// <summary>A failing test showed the bug of a goal before the fix, and became one of its checks.</summary>
        public const string GoalReproduced = "goal.reproduced";

        /// <summary>A C# file was read with the code it is connected with: who sets its properties, who takes its events.</summary>
        public const string ReadConnected = "read.connected";

        /// <summary>A map of the files closest to the request went with it.</summary>
        public const string RequestMap = "request.map";

        /// <summary>The steps of an earlier request like it went with the request.</summary>
        public const string RequestExample = "request.example";

        /// <summary>
        /// Bug requests that went through the fixed steps (agent.pipeline), those with a new test that failed because of the bug,
        /// those they finished, and the changes they tried.
        /// </summary>
        public const string PipelineStarted = "pipeline.started";
        public const string PipelineReproduced = "pipeline.reproduced";
        public const string PipelineFinished = "pipeline.finished";
        public const string PipelineTries = "pipeline.tries";

        /// <summary>Tries of a goal in copies of the repository (agent.goal.attempts), and how many of them passed.</summary>
        public const string GoalAttempts = "goal.attempts";
        public const string GoalAttemptsPassed = "goal.attemptsPassed";

        /// <summary>A picture attached to a request was described by the model of llm.visionModel.</summary>
        public const string PictureDescribed = "picture.described";

        /// <summary>A recipe went with the request.</summary>
        public const string RequestRecipe = "request.recipe";

        /// <summary>Parts of one or more skills went with the request.</summary>
        public const string RequestSkill = "request.skill";

        /// <summary>The model was asked which of the skills that have only a description fit the request.</summary>
        public const string RequestSkillAsked = "request.skillAsked";

        /// <summary>A skill went under a file of its kind that the model opened or changed.</summary>
        public const string FileSkill = "file.skill";

        /// <summary>The router offered more tools while a request ran; the model called a tool it had not been offered.</summary>
        public const string RouterWidened = "router.widened";
        public const string RouterHiddenCall = "router.hiddenCall";

        /// <summary>Steps all subagents took, and those that stopped at a limit; "subagent.explore" and so on count the calls.</summary>
        public const string SubagentSteps = "subagent.steps";
        public const string SubagentUnfinished = "subagent.unfinished";

        /// <summary>Subagents that reported without having looked at anything; the report says so.</summary>
        public const string SubagentUnseen = "subagent.unseen";

        /// <summary>The model of llm.escalation took over.</summary>
        public const string Escalated = "escalated";

        /// <summary>The length of all reports together.</summary>
        public const string SubagentReportChars = "subagent.reportChars";
        public const string ReviewAsked = "review.asked";

        /// <summary>The review was one reply beside the conversation, which had no room for it; and how often that found something wrong.</summary>
        public const string ReviewApart = "review.apart";
        public const string ReviewApartWrong = "review.apart.wrong";

        /// <summary>After half of the steps, or in a circle, a small model was told what its changes lack so far.</summary>
        public const string ReviewEarly = "review.early";

        /// <summary>A NumericUpDown, ProgressBar or TrackBar gets a value that is outside of its range: that throws.</summary>
        public const string ReviewNumberRange = "review.numberRange";

        /// <summary>A window shows a computed property now, and code changes what it reads without telling the window.</summary>
        public const string ReviewSilentProperty = "review.silentProperty";

        /// <summary>The request names two things on the screen together, and the change is about one of them.</summary>
        public const string ReviewLeftOut = "review.leftOut";

        /// <summary>A text with commas ("45,000") is read with Convert.ToInt32 or int.Parse, which throws.</summary>
        public const string ReviewFormattedNumber = "review.formattedNumber";

        /// <summary>The request says that the time of day does not count, and a changed method gives a date back with it.</summary>
        public const string ReviewTimeOfDay = "review.timeOfDay";

        /// <summary>The review pointed at a comparison that puts a number of the request on the wrong side ("5 or more" and "> 5").</summary>
        public const string ReviewBoundary = "review.boundary";

        /// <summary>The review pointed out that the request asks for tests and no test file was changed.</summary>
        public const string ReviewNoTests = "review.noTests";

        /// <summary>The request asks for tests at the limits, and the code has some that no changed test uses.</summary>
        public const string ReviewLimits = "review.limits";

        /// <summary>The request wants upper and lower case to be the same, and the new code tells them apart.</summary>
        public const string ReviewNoIgnoreCase = "review.noIgnoreCase";

        /// <summary>The request says how something has to look in a window, and nothing about the look of anything was changed.</summary>
        public const string ReviewNoLook = "review.noLook";

        /// <summary>The request asks for sizes or gaps in a window, and the change sets a property that does not make them.</summary>
        public const string ReviewLayout = "review.layout";

        /// <summary>The request names something, and no file has it.</summary>
        public const string ReviewNoName = "review.noName";

        /// <summary>The request names a kind of control for a new window, and the window has none.</summary>
        public const string ReviewNoControl = "review.noControl";

        /// <summary>The request asks for an order, and no changed code sorts.</summary>
        public const string ReviewNoOrder = "review.noOrder";

        /// <summary>The request speaks of a character, such as a double quote, and no string of the changed code has it.</summary>
        public const string ReviewNoCharacter = "review.noCharacter";

        /// <summary>Changed code checks a text before its spaces are off, counts parts after the empty ones were dropped, or keeps spaces that do not count.</summary>
        public const string ReviewTextParts = "review.textParts";

        /// <summary>Changed code writes rows with fewer or more columns than the header.</summary>
        public const string ReviewColumns = "review.columns";

        /// <summary>The request says that a quote inside a value is doubled, and the changed code writes quotes and doubles none.</summary>
        public const string ReviewQuotes = "review.quotes";

        /// <summary>The request says that nothing may change when it fails, and changed code changes something before it can throw.</summary>
        public const string ReviewHalfWay = "review.halfWay";

        /// <summary>Changed code tells keys apart by upper and lower case, and what it looks them up in does not.</summary>
        public const string ReviewOtherComparer = "review.otherComparer";

        /// <summary>Changed code casts an interface back to the class that it was made for.</summary>
        public const string ReviewCastBack = "review.castBack";

        /// <summary>The request tells to take something out of a class, and the changed code calls nothing that does.</summary>
        public const string ReviewNotTakenOut = "review.notTakenOut";

        /// <summary>The request added a method, and nothing calls it.</summary>
        public const string ReviewNeverCalled = "review.neverCalled";

        /// <summary>The review named DataBoundItem of a grid that has no DataSource.</summary>
        public const string ReviewUnboundRow = "review.unboundRow";

        /// <summary>The review named a decimal written with a number of digits that the request does not ask for.</summary>
        public const string ReviewDigits = "review.digits";

        /// <summary>The review named new code with nothing but a comment in it.</summary>
        public const string ReviewEmptyBody = "review.emptyBody";

        /// <summary>A new filter of a list asks for a property, and nothing calls Refresh() when that changes.</summary>
        public const string ReviewNoRefresh = "review.noRefresh";

        /// <summary>The review named a property change that is told with the name of a method or constructor.</summary>
        public const string ReviewRaisedName = "review.raisedName";

        /// <summary>Changed code writes an object as text that has no text of its own.</summary>
        public const string ReviewObjectAsText = "review.objectAsText";

        /// <summary>A number for a file gets a fixed number of decimals that the request does not give.</summary>
        public const string ReviewRounding = "review.rounding";
        /// <summary>The request asks to fix the code, and only tests were changed.</summary>
        public const string ReviewOnlyTests = "review.onlyTests";

        /// <summary>A type that was to be moved is still in the old file too.</summary>
        public const string ReviewNotMoved = "review.notMoved";

        /// <summary>What the request tells to remove or to move is still there.</summary>
        public const string ReviewNotRemoved = "review.notRemoved";

        /// <summary>The review showed the rules of the project's own skills that are about the new code.</summary>
        public const string ReviewRules = "review.rules";

        /// <summary>The server did not answer, or not to the end: asked again, up to twice.</summary>
        public const string ServerSilent = "server.silent";

        /// <summary>Code that was there before the request is a comment now.</summary>
        public const string ReviewCommentedOut = "review.commentedOut";

        /// <summary>A test was switched off or deleted, or a warning hidden, without the request asking for it.</summary>
        public const string ReviewWeakened = "review.weakened";

        /// <summary>What the review named was still in the code when the model said it was done: said once more, and again as long as something about it changes.</summary>
        public const string ReviewSaidAgain = "review.saidAgain";

        /// <summary>The model went on working after the review instead of confirming.</summary>
        public const string ReviewContinued = "review.continued";
        public const string ContextPruned = "context.pruned";

        /// <summary>Said what a file has, in short, because its text had to leave the conversation (agent.readDigest).</summary>
        public const string ContextDigest = "context.digest";

        /// <summary>Taking out all earlier reads made enough room, so no summary had to be written (agent.readDigest).</summary>
        public const string ContextNoSummary = "context.noSummary";
        public const string ContextSummarized = "context.summarized";

        /// <summary>What NexaCoder knows itself took the place of a summary, without a request to the model (agent.compaction).</summary>
        public const string ContextRecorded = "context.recorded";

        /// <summary>A summary in the middle of a request said what its changes leave open, because the results that said so went away.</summary>
        public const string SummaryOpen = "summary.open";

        /// <summary>A summary spoke of compile errors that are solved, and what goes under it says so.</summary>
        public const string SummarySolved = "summary.solved";
        public const string ContextDropped = "context.dropped";

        readonly object _lock = new();
        readonly SortedDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public void Count(string name, int by = 1)
        {
            lock (_lock)
            {
                _counts.TryGetValue(name, out var n);
                _counts[name] = n + by;
            }
        }

        public int this[string name]
        {
            get
            {
                lock (_lock) return _counts.TryGetValue(name, out var n) ? n : 0;
            }
        }

        /// <summary>The counts so far, by name; what never happened is left out.</summary>
        public IReadOnlyList<KeyValuePair<string, int>> Snapshot()
        {
            lock (_lock) return _counts.ToList();
        }
    }
}
