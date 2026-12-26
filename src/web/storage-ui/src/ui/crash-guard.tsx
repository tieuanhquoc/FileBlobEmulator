import { Component, type ReactNode } from "react";
import { ErrorMessage } from "./message";

interface CrashGuardProps {
    /** The next place starts without the error of the last one. */
    place: string;
    children: ReactNode;
}

/** Keeps the navigation usable when a screen has a bug, instead of leaving an empty page. */
export class CrashGuard extends Component<CrashGuardProps, { error?: unknown }> {
    override state: { error?: unknown } = {};

    static getDerivedStateFromError(error: unknown) {
        return { error };
    }

    override componentDidUpdate(previous: CrashGuardProps) {
        if (previous.place !== this.props.place && this.state.error !== undefined) this.setState({ error: undefined });
    }

    override render() {
        if (this.state.error === undefined) return this.props.children;
        return <ErrorMessage error={this.state.error} onRetry={() => this.setState({ error: undefined })} />;
    }
}
