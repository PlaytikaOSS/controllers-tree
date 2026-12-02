using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using Playtika.Controllers;
using Playtika.Controllers.Substitute;

namespace UnitTests.Controllers
{
    [TestFixture]
    public class ControllerTeardownTests
    {
        private const string OnStartFailed = "OnStart failed";
        private const string OnStopFailed = "OnStop failed";
        private const string DisposeFailed = "Dispose failed";
        private const string FlowFailed = "Flow failed";

        private CancellationTokenSource _cancellationTokenSource;

        /// <summary>
        /// Creates the token source that bounds the lifetime of the test root controller.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            _cancellationTokenSource = new CancellationTokenSource();
        }

        /// <summary>
        /// Cancels the token source, so the test root controller is stopped after each test.
        /// </summary>
        [TearDown]
        public void TearDown()
        {
            _cancellationTokenSource.Cancel();
            _cancellationTokenSource.Dispose();
        }

        /// <summary>
        /// A child that throws in OnStart and then in OnStop during cleanup must not stay in the parent's children.
        /// </summary>
        [Test]
        public void Execute_OnStartAndOnStopThrow_FailedChildLeavesTree()
        {
            var root = Launch(factory => new ThrowingController(factory, throwOnStart: true, throwOnStop: true, throwOnDispose: false));

            Assert.Throws<AggregateException>(() => root.Execute<ThrowingController>());

            Assert.AreEqual(nameof(TestRootController), root.DumpControllersTree());
        }

        /// <summary>
        /// When OnStart throws and a disposable throws during cleanup, the caller gets both exceptions, OnStart first.
        /// </summary>
        [Test]
        public void Execute_OnStartAndDisposableThrow_OnStartExceptionIsReported()
        {
            var root = Launch(factory => new ThrowingController(factory, throwOnStart: true, throwOnStop: false, throwOnDispose: true));

            var exception = Assert.Throws<AggregateException>(() => root.Execute<ThrowingController>());

            CollectionAssert.AreEqual(new[] { OnStartFailed, DisposeFailed }, Messages(exception));
        }

        /// <summary>
        /// When OnStop throws and a disposable throws while the tree is disposed, the caller gets both exceptions, OnStop first.
        /// </summary>
        [Test]
        public void Dispose_OnStopAndDisposableThrow_OnStopExceptionIsReported()
        {
            var root = Launch(factory => new ThrowingController(factory, throwOnStart: false, throwOnStop: true, throwOnDispose: true));
            root.Execute<ThrowingController>();

            var exception = Assert.Throws<AggregateException>(() => ((IDisposable)root).Dispose());

            CollectionAssert.AreEqual(new[] { OnStopFailed, DisposeFailed }, Messages(exception));
        }

        /// <summary>
        /// When OnFlowAsync throws and a disposable throws during cleanup, the caller gets both exceptions, the flow one first.
        /// </summary>
        [Test]
        public async Task ExecuteAndWaitResultAsync_FlowAndDisposableThrow_FlowExceptionIsReported()
        {
            var root = Launch(factory => new ThrowingControllerWithResult(factory));
            AggregateException exception = null;

            try
            {
                await root.ExecuteAndWaitResultAsync<ThrowingControllerWithResult>(_cancellationTokenSource.Token);
            }
            catch (AggregateException e)
            {
                exception = e;
            }

            Assert.IsNotNull(exception, "AggregateException expected");
            CollectionAssert.AreEqual(new[] { FlowFailed, DisposeFailed }, Messages(exception));
        }

        /// <summary>
        /// When a child disposable throws while the tree is disposed, the caller gets the exception without nested aggregates.
        /// </summary>
        [Test]
        public void Dispose_ChildDisposableThrows_ExceptionIsFlat()
        {
            var root = Launch(factory => new ThrowingController(factory, throwOnStart: false, throwOnStop: false, throwOnDispose: true));
            root.Execute<ThrowingController>();

            var exception = Assert.Throws<AggregateException>(() => ((IDisposable)root).Dispose());

            CollectionAssert.AreEqual(new[] { DisposeFailed }, Messages(exception));
        }

        /// <summary>
        /// When a grandchild throws in OnStop while the tree is disposed, the caller gets the exception without nested aggregates.
        /// </summary>
        [Test]
        public void Dispose_GrandchildOnStopThrows_ExceptionIsFlat()
        {
            var factory = new SubstituteControllerFactory();
            factory.AddInstance(new ParentController(factory));
            factory.AddInstance(new ThrowingController(factory, throwOnStart: false, throwOnStop: true, throwOnDispose: false));
            var root = new TestRootController(factory);
            root.LaunchTree(_cancellationTokenSource.Token);
            root.Execute<ParentController>();

            var exception = Assert.Throws<AggregateException>(() => ((IDisposable)root).Dispose());

            CollectionAssert.AreEqual(new[] { OnStopFailed }, Messages(exception));
        }

        /// <summary>
        /// When a failed child is disposed and its child completes the parent from OnStop, the child must be torn down once and its children list returned to the pool once.
        /// </summary>
        [Test]
        public async Task ExecuteAndWaitResultAsync_ChildFailsWhileGrandchildCompletesParent_ChildIsTornDownOnce()
        {
            var factory = new SubstituteControllerFactory();
            var parent = new CompletedByGrandchildController(factory);
            var child = new FailingChildController(factory);
            factory.AddInstance(parent);
            factory.AddInstance(child);
            factory.AddInstance(new ParentCompletingController(factory, parent.CompleteFromGrandchild));
            var root = new TestRootController(factory);
            root.LaunchTree(_cancellationTokenSource.Token);

            var parentTask = root.ExecuteAndWaitResultAsync<CompletedByGrandchildController>(_cancellationTokenSource.Token);
            child.FailFlow();
            await parentTask;

            Assert.AreEqual(1, child.StopCount);
            CollectionAssert.AreEqual(new[] { FlowFailed }, Messages(parent.ChildException));
        }

        /// <summary>
        /// When the tree is disposed and a grandchild completes its awaited ancestor from OnStop, every controller must be torn down once.
        /// </summary>
        [Test]
        public void Dispose_GrandchildCompletesAwaitedAncestor_ChildIsTornDownOnce()
        {
            var factory = new SubstituteControllerFactory();
            var parent = new CompletedOnTreeDisposeController(factory);
            var child = new StopCountingController(factory);
            factory.AddInstance(parent);
            factory.AddInstance(child);
            factory.AddInstance(new ParentCompletingController(factory, parent.CompleteFromGrandchild));
            var root = new TestRootController(factory);
            root.LaunchTree(_cancellationTokenSource.Token);
            root.ExecuteAndWaitResultAsync<CompletedOnTreeDisposeController>(_cancellationTokenSource.Token).Forget();

            Assert.DoesNotThrow(() => ((IDisposable)root).Dispose());

            Assert.AreEqual(1, child.StopCount);
            Assert.AreEqual(1, parent.StopCount);
        }

        /// <summary>
        /// When the tree is disposed and a child disposable completes the awaited parent, the parent must be disposed once.
        /// </summary>
        [Test]
        public void Dispose_ChildDisposableCompletesAwaitedParent_ParentIsDisposedOnce()
        {
            var factory = new SubstituteControllerFactory();
            var parent = new CompletedByChildDisposeController(factory);
            factory.AddInstance(parent);
            factory.AddInstance(new CompletingOnDisposeController(factory, parent.CompleteFromChild));
            var root = new TestRootController(factory);
            root.LaunchTree(_cancellationTokenSource.Token);
            root.ExecuteAndWaitResultAsync<CompletedByChildDisposeController>(_cancellationTokenSource.Token).Forget();

            Assert.DoesNotThrow(() => ((IDisposable)root).Dispose());
        }

        /// <summary>
        /// Launches a test root controller whose factory returns the controller created by <paramref name="createController"/>.
        /// </summary>
        /// <typeparam name="T">The type of the controller the factory returns.</typeparam>
        /// <param name="createController">Creates the controller instance from the factory.</param>
        /// <returns>The launched test root controller.</returns>
        private TestRootController Launch<T>(Func<IControllerFactory, T> createController)
            where T : IController
        {
            var factory = new SubstituteControllerFactory();
            factory.AddInstance(createController(factory));
            var root = new TestRootController(factory);
            root.LaunchTree(_cancellationTokenSource.Token);
            return root;
        }

        /// <summary>
        /// Returns the messages of the direct inner exceptions, so nested aggregates show up as a mismatch.
        /// </summary>
        /// <param name="exception">The exception thrown by the controller tree.</param>
        /// <returns>The messages of the inner exceptions in order.</returns>
        private static string[] Messages(AggregateException exception) =>
            exception.InnerExceptions.Select(e => e.Message).ToArray();

        private class ThrowingController : ControllerBase
        {
            private readonly bool _throwOnStart;
            private readonly bool _throwOnStop;
            private readonly bool _throwOnDispose;

            /// <summary>
            /// Creates a controller that throws from the places selected by the flags.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            /// <param name="throwOnStart">Throw from OnStart.</param>
            /// <param name="throwOnStop">Throw from OnStop.</param>
            /// <param name="throwOnDispose">Add a disposable that throws when the controller is disposed.</param>
            public ThrowingController(IControllerFactory factory, bool throwOnStart, bool throwOnStop, bool throwOnDispose)
                : base(factory)
            {
                _throwOnStart = throwOnStart;
                _throwOnStop = throwOnStop;
                _throwOnDispose = throwOnDispose;
            }

            /// <summary>
            /// Adds the throwing disposable and throws when the controller is configured to fail in OnStart.
            /// </summary>
            protected override void OnStart()
            {
                if (_throwOnDispose)
                {
                    AddDisposable(new DisposableToken(() => throw new InvalidOperationException(DisposeFailed)));
                }

                if (_throwOnStart)
                {
                    throw new InvalidOperationException(OnStartFailed);
                }
            }

            /// <summary>
            /// Throws when the controller is configured to fail in OnStop.
            /// </summary>
            protected override void OnStop()
            {
                if (_throwOnStop)
                {
                    throw new InvalidOperationException(OnStopFailed);
                }
            }
        }

        private class ParentController : ControllerBase
        {
            /// <summary>
            /// Creates a controller that runs a ThrowingController as its child.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            public ParentController(IControllerFactory factory)
                : base(factory)
            {
            }

            /// <summary>
            /// Executes the child controller.
            /// </summary>
            protected override void OnStart() => Execute<ThrowingController>();
        }

        private class ThrowingControllerWithResult : ControllerWithResultBase
        {
            /// <summary>
            /// Creates a controller whose flow and disposable both throw.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            public ThrowingControllerWithResult(IControllerFactory factory)
                : base(factory)
            {
            }

            /// <summary>
            /// Adds a disposable that throws when the controller is disposed.
            /// </summary>
            protected override void OnStart() =>
                AddDisposable(new DisposableToken(() => throw new InvalidOperationException(DisposeFailed)));

            /// <summary>
            /// Throws to fail the flow.
            /// </summary>
            /// <param name="cancellationToken">The controller cancellation token.</param>
            /// <returns>Never returns.</returns>
            protected override UniTask OnFlowAsync(CancellationToken cancellationToken) =>
                throw new InvalidOperationException(FlowFailed);
        }

        private class CompletedByGrandchildController : ControllerWithResultBase
        {
            /// <summary>
            /// Creates a controller that waits for a failing child and is completed by its grandchild.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            public CompletedByGrandchildController(IControllerFactory factory)
                : base(factory)
            {
            }

            /// <summary>
            /// The exception thrown by the failing child, together with any teardown exceptions.
            /// </summary>
            public AggregateException ChildException { get; private set; }

            /// <summary>
            /// Completes the controller. The grandchild calls it from OnStop.
            /// </summary>
            public void CompleteFromGrandchild() => Complete();

            /// <summary>
            /// Waits for the failing child and keeps the exception it throws.
            /// </summary>
            /// <param name="cancellationToken">The controller cancellation token.</param>
            protected override async UniTask OnFlowAsync(CancellationToken cancellationToken)
            {
                try
                {
                    await ExecuteAndWaitResultAsync<FailingChildController>(cancellationToken);
                }
                catch (Exception exception)
                {
                    ChildException = exception as AggregateException ?? new AggregateException(exception);
                }
            }
        }

        private class FailingChildController : ControllerWithResultBase
        {
            private readonly UniTaskCompletionSource _flow = new();

            /// <summary>
            /// Creates a controller that starts a grandchild and then fails its flow.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            public FailingChildController(IControllerFactory factory)
                : base(factory)
            {
            }

            /// <summary>
            /// How many times OnStop was called.
            /// </summary>
            public int StopCount { get; private set; }

            /// <summary>
            /// Executes the grandchild.
            /// </summary>
            protected override void OnStart() => Execute<ParentCompletingController>();

            /// <summary>
            /// Counts the calls.
            /// </summary>
            protected override void OnStop() => StopCount++;

            /// <summary>
            /// Fails the flow that is waiting.
            /// </summary>
            public void FailFlow() => _flow.TrySetException(new InvalidOperationException(FlowFailed));

            /// <summary>
            /// Waits until <see cref="FailFlow"/> is called.
            /// </summary>
            /// <param name="cancellationToken">The controller cancellation token.</param>
            /// <returns>The flow that fails when <see cref="FailFlow"/> is called.</returns>
            protected override UniTask OnFlowAsync(CancellationToken cancellationToken) => _flow.Task;
        }

        private class CompletedOnTreeDisposeController : ControllerWithResultBase
        {
            /// <summary>
            /// Creates a controller that waits for its result and is completed by its grandchild.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            public CompletedOnTreeDisposeController(IControllerFactory factory)
                : base(factory)
            {
            }

            /// <summary>
            /// How many times OnStop was called.
            /// </summary>
            public int StopCount { get; private set; }

            /// <summary>
            /// Completes the controller. The grandchild calls it from OnStop.
            /// </summary>
            public void CompleteFromGrandchild() => Complete();

            /// <summary>
            /// Executes the child.
            /// </summary>
            protected override void OnStart() => Execute<StopCountingController>();

            /// <summary>
            /// Counts the calls.
            /// </summary>
            protected override void OnStop() => StopCount++;
        }

        private class CompletedByChildDisposeController : ControllerWithResultBase
        {
            /// <summary>
            /// Creates a controller that waits for its result and is completed when its child is disposed.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            public CompletedByChildDisposeController(IControllerFactory factory)
                : base(factory)
            {
            }

            /// <summary>
            /// Completes the controller. The child calls it from its disposable.
            /// </summary>
            public void CompleteFromChild() => Complete();

            /// <summary>
            /// Executes the child.
            /// </summary>
            protected override void OnStart() => Execute<CompletingOnDisposeController>();
        }

        private class CompletingOnDisposeController : ControllerBase
        {
            private readonly Action _onDispose;

            /// <summary>
            /// Creates a controller that runs a callback when it is disposed.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            /// <param name="onDispose">The callback to run on dispose.</param>
            public CompletingOnDisposeController(IControllerFactory factory, Action onDispose)
                : base(factory)
            {
                _onDispose = onDispose;
            }

            /// <summary>
            /// Adds a disposable that runs the callback.
            /// </summary>
            protected override void OnStart() => AddDisposable(new DisposableToken(_onDispose));
        }

        private class StopCountingController : ControllerBase
        {
            /// <summary>
            /// Creates a controller that starts a grandchild and counts its OnStop calls.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            public StopCountingController(IControllerFactory factory)
                : base(factory)
            {
            }

            /// <summary>
            /// How many times OnStop was called.
            /// </summary>
            public int StopCount { get; private set; }

            /// <summary>
            /// Executes the grandchild.
            /// </summary>
            protected override void OnStart() => Execute<ParentCompletingController>();

            /// <summary>
            /// Counts the calls.
            /// </summary>
            protected override void OnStop() => StopCount++;
        }

        private class ParentCompletingController : ControllerBase
        {
            private readonly Action _onStop;

            /// <summary>
            /// Creates a controller that runs a callback from OnStop.
            /// </summary>
            /// <param name="factory">The controller factory.</param>
            /// <param name="onStop">The callback to run from OnStop.</param>
            public ParentCompletingController(IControllerFactory factory, Action onStop)
                : base(factory)
            {
                _onStop = onStop;
            }

            /// <summary>
            /// Runs the callback.
            /// </summary>
            protected override void OnStop() => _onStop();
        }
    }
}
