using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;
using UnityEngine.Pool;

namespace Playtika.Controllers
{
    public abstract partial class ControllerBase : IController, IDisposable
    {
        private readonly List<IController> _childControllers;
        private readonly ControllerCompositeDisposable _compositeDisposables = new ();
        private readonly IControllerFactory _controllerFactory;
        private string _name;
        private CancellationToken _lifetimeToken;
        private CancellationTokenSource _lifetimeTokenSource;
        private ControllerState _state;

        public string Name
        {
            get
            {
                if (string.IsNullOrEmpty(_name))
                {
                    _name = GetType().Name;
                }
                return _name;
            }
        }

        protected CancellationToken CancellationToken => _lifetimeToken;

        CancellationToken IController.CancellationToken => _lifetimeToken;

        partial void ProfileOnCreated();
        partial void ProfileOnStart();
        partial void ProfileOnStop();

        protected ControllerBase(IControllerFactory controllerFactory)
        {
            _controllerFactory = controllerFactory;
            _childControllers = ListPool<IController>.Get();
            _state = ControllerState.Created;
        }

        public void AddDisposable(IDisposable disposable)
        {
            _compositeDisposables.Add(disposable);
        }

        public void AddDisposables(IEnumerable<IDisposable> collection)
        {
            _compositeDisposables.AddRange(collection);
        }

        protected virtual void OnStart()
        {
        }

        protected virtual void OnStop()
        {
        }

        void IController.Initialize(
            CancellationToken externalCancellationToken,
            CancellationToken parentCancellationToken)
        {
            switch (_state)
            {
                case ControllerState.Created:
                {
                    _lifetimeTokenSource = CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken, parentCancellationToken);
                    AddDisposable(_lifetimeTokenSource);
                    _lifetimeToken = _lifetimeTokenSource.Token;
                    _lifetimeToken.ThrowIfCancellationRequested();
                    _state = ControllerState.Initialized;
                    ProfileOnCreated();
                    break;
                }
                default:
                    throw new InvalidOperationException($"{Name} Initialized called from non-'Created' state. Current state: {_state}");
            }
        }

        void IController.Start()
        {
            switch (_state)
            {
                case ControllerState.Initialized:
                {
                    _state = ControllerState.Running;
                    OnStart();
                    ProfileOnStart();
                    break;
                }
                default:
                    throw new InvalidOperationException($"{Name} Controller should be initialized before adding. Current state: {_state}");
            }
        }

        void IDisposable.Dispose()
        {
            try
            {
                ((IController)this).Stop();
            }
            catch (Exception stopException)
            {
                try
                {
                    DisposeInternal();
                }
                catch (Exception disposeException)
                {
                    throw FlatAggregate(stopException, disposeException);
                }

                throw;
            }

            DisposeInternal();
        }

        void IController.Stop()
        {
            switch (_state)
            {
                case ControllerState.Created:
                case ControllerState.Initialized:
                case ControllerState.Running:
                    StopChildrenAndSelf();
                    break;
                case ControllerState.Stopped:
                case ControllerState.Disposed:
                    break;
                default:
                    throw new InvalidOperationException($"{Name} Controller can not be stopped from current state: {_state}");
            }
        }

        /// <summary>
        /// Disposes a controller that has already failed. If the cleanup throws too,
        /// both exceptions are thrown together, so the root cause is not lost.
        /// </summary>
        /// <param name="controller">The failed controller.</param>
        /// <param name="rootCauseException">The exception that made the controller fail.</param>
        private static void DisposeAfterFailure(IController controller, Exception rootCauseException)
        {
            try
            {
                controller.Dispose();
            }
            catch (Exception teardownException)
            {
                throw FlatAggregate(rootCauseException, teardownException);
            }
        }

        /// <summary>
        /// Combines two exceptions into one AggregateException without nested aggregates.
        /// </summary>
        /// <param name="first">The exception that happened first.</param>
        /// <param name="second">The exception that happened after it.</param>
        /// <returns>An AggregateException with the inner exceptions of both, in order.</returns>
        private static AggregateException FlatAggregate(Exception first, Exception second)
        {
            return new AggregateException(new AggregateException(first, second).Flatten().InnerExceptions);
        }

        /// <summary>
        /// Combines exceptions into one AggregateException without nested aggregates.
        /// </summary>
        /// <param name="exceptions">The exceptions in the order they happened.</param>
        /// <returns>An AggregateException with the inner exceptions of all of them, in order.</returns>
        private static AggregateException FlatAggregate(IEnumerable<Exception> exceptions)
        {
            return new AggregateException(new AggregateException(exceptions).Flatten().InnerExceptions);
        }

        private void DisposeInternal()
        {
            switch (_state)
            {
                case ControllerState.Initialized:
                case ControllerState.Running:
                case ControllerState.Stopped:
                {
                    _state = ControllerState.Disposed;
                    try
                    {
                        _lifetimeTokenSource?.Cancel();
                        _compositeDisposables.Dispose();
                    }
                    finally
                    {
                        ListPool<IController>.Release(_childControllers);
                    }
                    break;
                }

                case ControllerState.Disposed:
                    break;

                default:
                    throw new InvalidOperationException($"{Name} Controller can not be disposed from current state: {_state}");
            }
        }

        private void AddChild(IController controller)
        {
            _childControllers.Add(controller);
        }

        private void RemoveChild(IController controller)
        {
            _childControllers.Remove(controller);
        }

        private void StopChildrenAndSelf()
        {
            using var poolToken = ListPool<Exception>.Get(out var exceptions);
            var childControllers = _childControllers.ToArray();
            foreach (var child in childControllers)
            {
                try
                {
                    child.Stop();
                }
                catch (Exception exception)
                {
                    exceptions.Add(exception);
                }
            }

            if (_state is ControllerState.Stopped or ControllerState.Disposed)
            {
                if (exceptions.Any())
                {
                    throw FlatAggregate(exceptions);
                }

                return;
            }

            AddDisposables(_childControllers);
            _state = ControllerState.Stopped;

            try
            {
                OnStop();
            }
            catch (Exception exception)
            {
                if (exceptions.Any())
                {
                    exceptions.Add(exception);
                }
                else
                {
                    throw;
                }
            }

            if (exceptions.Any())
            {
                throw FlatAggregate(exceptions);
            }

            ProfileOnStop();
        }

        public override string ToString()
        {
            return _state switch
            {
                ControllerState.Running => Name,
                _ => $"{Name} : {_state}"
            };
        }
    }
}
