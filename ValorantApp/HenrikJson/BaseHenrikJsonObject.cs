namespace ValorantApp
{
    public class JsonObjectHenrik<T>
    {
        public string? Status { get; set; }
        public T? Data { get; set; }
        public List<ErrorsJson>? Errors { get; set; }
    }

    public class ErrorsJson
    {
        public int? Code { get; set; }
        public string? Message { get; set; }
        public int? Status { get; set; }
        public object? Details { get; set; }
    }
}