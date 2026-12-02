using System;
using System.Threading.Tasks;

namespace Emby.AudioRemover.Core
{
    /// <summary>
    /// One piece of slow work at a time, done off the web request, with its last result kept so that a page can ask
    /// for it again. (Up to 1.0.2 "Clean up old backup files" looked through the libraries inside one web request:
    /// the count was lost when the page was drawn again or the request was cut off.)
    /// </summary>
    public class BackgroundJob<T> where T : class
    {
        public class State
        {
            public bool Running;
            /// <summary>What the running work is doing, as given to Start.</summary>
            public string Doing;
            public DateTime StartedUtc;
            /// <summary>The last finished work's result; null when it failed or nothing ran yet.</summary>
            public T Result;
            public string Error;
            public DateTime FinishedUtc;
        }

        private readonly object _lock = new object();
        private State _state = new State();

        /// <summary>Starts the work unless some is going. False: it was already going, nothing started.</summary>
        public bool Start(string doing, Func<T> work, Func<DateTime> now = null, bool inline = false)
        {
            now = now ?? (() => DateTime.UtcNow);
            lock (_lock)
            {
                if (_state.Running) return false;
                _state = new State { Running = true, Doing = doing, StartedUtc = now() };
            }
            Action run = () =>
            {
                T result = null;
                string error = null;
                try { result = work(); }
                catch (Exception ex) { error = ex.Message; }
                lock (_lock) _state = new State { Result = result, Error = error, FinishedUtc = now() };
            };
            if (inline) run(); else Task.Run(run);
            return true;
        }

        public State Get()
        {
            lock (_lock) return _state;
        }

        /// <summary>Forgets the last result. Does nothing while work is going.</summary>
        public void Clear()
        {
            lock (_lock) if (!_state.Running) _state = new State();
        }
    }
}
