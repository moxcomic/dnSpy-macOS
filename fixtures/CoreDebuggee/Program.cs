using System.Threading;
static class Program {
    static int Work(int a) {
        int x = a;
        x = x + 1;
        return x;
    }
    static void Main() {
        int t = 0;
        while (true) { t = Work(t); Thread.Sleep(50); }
    }
}
