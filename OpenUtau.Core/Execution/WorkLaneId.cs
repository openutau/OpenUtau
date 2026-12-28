namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Identifies the execution context (lane) a piece of code is running on.
    /// </summary>
    public enum WorkLaneId {
        None = 0,
        Ui = 1,
        Audio = 2,
        DocWorker = 3,
        CpuRender = 4,
        Inference = 5,
        Io = 6,
        Save = 7,
    }
}
